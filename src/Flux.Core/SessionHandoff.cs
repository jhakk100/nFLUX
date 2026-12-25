using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Flux.Core.Rooms;

namespace Flux.Core;

/// <summary>Only submitted goals and authoritative completed answers. Never model or file configuration.</summary>
public sealed record HandoffTurn(Guid UserId, DateTimeOffset UserAt, string Goal,
    Guid AssistantId, DateTimeOffset AssistantAt, string Decision);
public sealed record SessionHandoff(int Version, Guid SessionId, Guid OriginDeviceId,
    string Title, int Revision, string HeadSha256, HandoffTurn[] Turns);
public enum HandoffOutcome { Imported, Appended, AlreadyCurrent }

public static class SessionHandoffCodec
{
    public const int MaxBytes = 1024 * 1024;
    public const int MaxTurns = 128;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        MaxDepth = 8, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static SessionHandoff Create(Guid session, Guid origin, string title, IEnumerable<HandoffTurn> turns)
    {
        var list = turns.Take(MaxTurns + 1).ToArray();
        var value = new SessionHandoff(1,session,origin,title,list.Length,"",list);
        Validate(value, false);
        value = value with { HeadSha256 = Hash(value) };
        _ = Encode(value); // Ensure this exact snapshot fits the bounded transfer.
        return value;
    }

    public static byte[] Encode(SessionHandoff value)
    {
        Validate(value,true);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value,Json);
        if (bytes.Length > MaxBytes) throw new InvalidOperationException("Session snapshot exceeds the 1 MiB transfer limit.");
        return bytes;
    }

    public static SessionHandoff Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is < 1 or > MaxBytes) throw new InvalidOperationException("Invalid session snapshot size.");
        using var doc = JsonDocument.Parse(bytes.ToArray(),new JsonDocumentOptions { MaxDepth=8 });
        Fields(doc.RootElement,"version","sessionId","originDeviceId","title","revision","headSha256","turns");
        var turns = doc.RootElement.GetProperty("turns");
        if (turns.ValueKind != JsonValueKind.Array || turns.GetArrayLength() > MaxTurns) throw new JsonException();
        foreach (var item in turns.EnumerateArray())
            Fields(item,"userId","userAt","goal","assistantId","assistantAt","decision");
        var decoded = doc.RootElement.Deserialize<SessionHandoff>(Json) ?? throw new JsonException();
        Validate(decoded,true);
        return decoded;
    }

    private static void Fields(JsonElement element,params string[] fields)
    {
        if (element.ValueKind != JsonValueKind.Object) throw new JsonException();
        var missing = new HashSet<string>(fields,StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
            if (!missing.Remove(property.Name)) throw new JsonException();
        if (missing.Count != 0) throw new JsonException();
    }

    private static string Hash(SessionHandoff value) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            value.Version,value.SessionId,value.OriginDeviceId,value.Title,value.Revision,value.Turns
        },Json)));

    private static bool ValidUnicode(string text)
    {
        try { _=new UTF8Encoding(false,true).GetByteCount(text); return true; }
        catch (EncoderFallbackException) { return false; }
    }

    internal static void Validate(SessionHandoff value,bool verifyHash)
    {
        if (value is null || value.Version != 1 || value.SessionId == Guid.Empty || value.OriginDeviceId == Guid.Empty ||
            string.IsNullOrWhiteSpace(value.Title) || value.Title.Length > 160 || value.Title.Any(char.IsControl) || !ValidUnicode(value.Title) ||
            value.Turns is null || value.Turns.Length > MaxTurns || value.Revision != value.Turns.Length)
            throw new InvalidOperationException("Invalid session snapshot.");
        var ids = new HashSet<Guid>();
        int size = 0;
        foreach (var turn in value.Turns)
        {
            if (turn == null || turn.UserId == Guid.Empty || turn.AssistantId == Guid.Empty ||
                !ids.Add(turn.UserId) || !ids.Add(turn.AssistantId) ||
                turn.UserAt == default || turn.AssistantAt == default || turn.UserAt.Offset != TimeSpan.Zero ||
                turn.AssistantAt.Offset != TimeSpan.Zero ||
                string.IsNullOrWhiteSpace(turn.Goal) || turn.Goal.Length > RoomService.MaxGoal ||
                string.IsNullOrWhiteSpace(turn.Decision) || turn.Decision.Length > RoomService.MaxDecision ||
                !ValidUnicode(turn.Goal) || !ValidUnicode(turn.Decision))
                throw new InvalidOperationException("Invalid completed conversation pair.");
            size = checked(size + turn.Goal.Length + turn.Decision.Length);
            if (size > MaxBytes) throw new InvalidOperationException("Session snapshot too large.");
        }
        if (verifyHash && (value.HeadSha256 is not { Length:64 } || value.HeadSha256 != Hash(value)))
            throw new InvalidOperationException("Session revision hash mismatch.");
    }

    /// <summary>Require every existing committed pair to be an exact prefix, never silently merge branches.</summary>
    internal static int Compare(HandoffTurn[] existing,SessionHandoff incoming)
    {
        Validate(incoming,true);
        if (existing.Length > incoming.Turns.Length)
            throw new InvalidOperationException("This device has a newer session; the offered revision is stale.");
        if (!existing.SequenceEqual(incoming.Turns.Take(existing.Length)))
            throw new InvalidOperationException("Session histories diverged. Both copies are unchanged.");
        return incoming.Turns.Length - existing.Length;
    }
}

/// <summary>Coordinates chosen session metadata with the actual RoomService conversation history.</summary>
public sealed class SessionHandoffService(FluxService sessions,RoomService rooms)
{
    public SessionHandoff Capture(Guid sessionId,bool userApproved=false)
    {
        if (!userApproved) throw new UnauthorizedAccessException();
        var session = sessions.HandoffExportIdentity(sessionId);
        var turns = rooms.HandoffCompletedTurns(session.ProjectId,session.Id);
        return SessionHandoffCodec.Create(session.Id,session.HandoffOriginDeviceId!.Value,session.Title,turns);
    }

    public void SetShared(Guid project,Guid sessionId,bool shared,bool userApproved=false)
    {
        if (!userApproved) throw new UnauthorizedAccessException();
        if (!sessions.SessionScopes().Any(s => s.SessionId==sessionId && s.ProjectId==project))
            throw new ArgumentException("Selected session does not belong to the project.");
        // No moving a session that cannot be safely handed off.
        if (shared) _ = rooms.HandoffCompletedTurns(project,sessionId);
        sessions.SetSessionShared(sessionId,shared,true);
    }

    public Guid TargetProject(Guid selectedProject,SessionHandoff handoff)
        => sessions.HandoffTargetProject(selectedProject,handoff);

    /// <summary>
    /// Verify exact target and append only. Session catalog and room transcript are independent
    /// atomic files: if a new catalog row is saved but room persistence fails, the empty
    /// same-ID row remains retryable. No previous conversation bytes are deleted/replaced.
    /// </summary>
    public HandoffOutcome Import(Guid selectedProject, SessionHandoff handoff,bool userApproved=false)
    {
        if (!userApproved) throw new UnauthorizedAccessException();
        _ = SessionHandoffCodec.Encode(handoff);
        var copy = SessionHandoffCodec.Decode(SessionHandoffCodec.Encode(handoff));
        var target = sessions.HandoffTargetProject(selectedProject,copy);
        rooms.PreviewHandoffImport(target,copy);
        bool created = sessions.EnsureHandoffSession(target,copy);
        int appended = rooms.AppendHandoff(target,copy);
        return created ? HandoffOutcome.Imported : appended == 0 ? HandoffOutcome.AlreadyCurrent : HandoffOutcome.Appended;
    }
}
