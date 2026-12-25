using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Flux.Core;

internal sealed class FluxStore(string filePath)
{
    private const int CurrentSchema = 2;
    private const int SeededSchema = 3;
    private const int PersonalSchema = 4;
    private bool _legacyLoaded;
    private readonly AtomicStateFile _file = new(filePath);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.All),
        Converters = { new JsonStringEnumConverter() },
    };

    private sealed record Envelope(int SchemaVersion, FluxSnapshot State);

    public static string? RestoreBackup(string path) =>
        new AtomicStateFile(path).Restore(candidate => _ = new FluxStore(candidate).Load());

    public FluxSnapshot? Load()
    {
        using var stream = _file.Open();
        if (stream is null)
            return null;

        try
        {
            // Inspect explicit v2 metadata before deserializing; absent workspace fields
            // in v1 are valid, but a damaged v2 archive must not silently erase them.
            using var document = JsonDocument.Parse(stream);
            if (!document.RootElement.TryGetProperty("SchemaVersion", out var version))
                throw new JsonException("Missing state schema.");
            if (!version.TryGetInt32(out int schema) || schema is not (1 or CurrentSchema or SeededSchema or PersonalSchema))
                throw new IOException("Unsupported state schema.");
            var envelope = document.Deserialize<Envelope>(JsonOptions)
                ?? throw new JsonException("Missing state envelope.");
            Validate(envelope.State);
            if (schema < PersonalSchema && envelope.State.Projects.Any(p=>p.IsPersonal))
                throw new JsonException("Personal workspace marker requires schema 4.");
            // Only the original default at position zero with its exact old name is
            // recognized; never classify another project just because of its name.
            var state=envelope.State;
            if(schema<PersonalSchema && state.Projects[0].Name=="개인 작업")
            {
                var projects=state.Projects.ToArray();
                projects[0]=projects[0] with {IsPersonal=true};
                state=state with {Projects=projects};
            }
            if (schema < SeededSchema && envelope.State.Sessions.Any(s=>s.SamplingSeed.HasValue))
                throw new JsonException("Sampling seed requires schema 3.");
            if (envelope.SchemaVersion >= CurrentSchema)
            {
                foreach (var project in document.RootElement.GetProperty("State").GetProperty("Projects").EnumerateArray())
                    if (!project.TryGetProperty("WorkspaceFolder", out _))
                        throw new JsonException("Missing workspace field.");
                return state;
            }
            _legacyLoaded = true;
            // A v1 archive never assigned workspace metadata. Do not infer a binding.
            return state with
            {
                Projects = state.Projects.Select(p => p with { WorkspaceFolder = null }).ToArray()
            };
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            // Never silently reset a corrupt or incompatible database.
            throw new IOException("FLUX 상태 파일을 읽을 수 없습니다. 기존 파일은 변경하지 않았습니다.", ex);
        }
    }

    public void Save(FluxSnapshot state)
    {
        _file.Write(output => JsonSerializer.Serialize(output, new Envelope(state.Projects.Any(p=>p.IsPersonal)?PersonalSchema:state.Sessions.Any(s=>s.SamplingSeed.HasValue)?SeededSchema:CurrentSchema, state), JsonOptions), _legacyLoaded);
        _legacyLoaded = false;
    }

    private static void Validate(FluxSnapshot state)
    {
        if (state is null || state.Projects is null || state.Sessions is null || state.HandoffDeviceId == Guid.Empty)
            throw new JsonException("Invalid state.");
        if (state.Projects.Length == 0)
            throw new JsonException("No projects.");
        if (state.Projects.Any(p => p is null || p.Id == Guid.Empty || string.IsNullOrWhiteSpace(p.Name) || p.Name.Length > 100
                || !ProjectFolder.IsStoredPath(p.WorkspaceFolder))
            || state.Projects.Select(p => p.Id).Distinct().Count() != state.Projects.Length ||
            state.Projects.Count(p=>p.IsPersonal)>1)
            throw new JsonException("Invalid projects.");

        var projectIds = state.Projects.Select(p => p.Id).ToHashSet();
        if (state.Sessions.Any(s => s is null || s.Id == Guid.Empty || s.HandoffOriginDeviceId == Guid.Empty || !projectIds.Contains(s.ProjectId)
            || string.IsNullOrWhiteSpace(s.Title) || s.Title.Length > 160 || s.Messages is null || s.JobHistory is null ||
            !SessionRoleTag.IsStored(s.RoleTag) || s.SamplingSeed < 0)
            || state.Sessions.Select(s => s.Id).Distinct().Count() != state.Sessions.Length ||
            state.Sessions.Where(s => s.RoleTag != null).GroupBy(s => (s.ProjectId,s.RoleTag)).Any(g => g.Count() > 1) ||
            state.Sessions.Where(s=>s.SamplingSeed.HasValue).GroupBy(s=>(s.ProjectId,s.SamplingSeed)).Any(g=>g.Count()>1))
            throw new JsonException("Invalid sessions.");

        foreach (var session in state.Sessions)
        {
            var ids = new HashSet<Guid>();
            MessageInfo? previous = null;
            foreach (var message in session.Messages)
            {
                if (message is null || message.Id == Guid.Empty || !ids.Add(message.Id) ||
                    string.IsNullOrWhiteSpace(message.Content) || message.Role is not ("user" or "assistant") ||
                    (message.Role == "assistant" && previous?.Role != "user") ||
                    message.Content.Length > (message.Role == "user" ? FluxService.MaxPromptLength : FluxService.MaxResultLength))
                    throw new JsonException("Invalid messages.");
                previous = message;
            }
            if (session.Job is { } current)
            {
                ValidateJob(current);
                int index = session.Messages.Length - (current.Status == JobStatus.Completed ? 2 : 1);
                if (index < 0 || session.Messages[index].Role != "user" || session.Messages[index].Content != current.Prompt ||
                    (current.Status == JobStatus.Completed && previous?.Role != "assistant"))
                    throw new JsonException("Job transcript mismatch.");
            }
            foreach (var job in session.JobHistory)
            {
                ValidateJob(job);
                if (job.Status is JobStatus.Planning or JobStatus.Running or JobStatus.Synthesizing)
                    throw new JsonException("Active job in history.");
            }
        }
    }

    private static void ValidateJob(JobInfo job)
    {
        if (job is null || job.Id == Guid.Empty || job.Revision < 1
            || string.IsNullOrWhiteSpace(job.Prompt) || string.IsNullOrWhiteSpace(job.Provider)
            || job.Prompt.Length > FluxService.MaxPromptLength || job.Provider.Length > 256
            || !Enum.IsDefined(job.Status) || job.Tasks is null || job.Tasks.Length > FluxService.MaxTasks
            || (job.Status == JobStatus.Planning && job.Tasks.Length != 0)
            || (job.Tasks.Length == 0 && job.Status is JobStatus.Running or JobStatus.Completed or JobStatus.Synthesizing)
            || job.Tasks.Any(t => t is null || t.Id == Guid.Empty || !Enum.IsDefined(t.Status)
                || string.IsNullOrWhiteSpace(t.Title) || string.IsNullOrWhiteSpace(t.Instruction)
                || t.Title.Length > 120 || t.Instruction.Length > 8000 || t.Result?.Length > FluxService.MaxResultLength
                || (t.Status == WorkStatus.Completed ? string.IsNullOrWhiteSpace(t.Result) : t.Result != null))
            || job.Tasks.Select(t => t.Id).Distinct().Count() != job.Tasks.Length)
            throw new JsonException("Invalid job.");
        var unfinished = job.Tasks.SkipWhile(t => t.Status == WorkStatus.Completed);
        if (unfinished.Any(t => t.Status == WorkStatus.Completed) ||
            (job.Status is JobStatus.Completed or JobStatus.Synthesizing && unfinished.Any()) ||
            (job.Status == JobStatus.Running && (unfinished.Skip(1).Any(t => t.Status != WorkStatus.Pending)
                || unfinished.Any(t => t.Status is WorkStatus.Cancelled or WorkStatus.Failed))) ||
            (job.Status is JobStatus.Interrupted or JobStatus.Cancelled or JobStatus.Failed &&
                unfinished.Any(t => t.Status is WorkStatus.Pending or WorkStatus.Running)))
            throw new JsonException("Invalid task checkpoint.");
    }
}

/// <summary>One prior generation per file, independent of the immutable v1 migration copy.
/// Compare the bytes originally loaded under a short writer lock so a stale service
/// cannot replace a newer revision, including after a restart or external edit.</summary>
internal sealed class AtomicStateFile(string path)
{
    private readonly string _path = Path.GetFullPath(path);
    private string DirectoryPath => Path.GetDirectoryName(_path)!;
    private string Recovery => Path.Combine(DirectoryPath, ".nflux-recovery");
    private string Backup => Path.Combine(Recovery, Path.GetFileName(_path) + ".bak");
    private byte[]? _generation;

    public FileStream? Open()
    {
        if (!File.Exists(_path))
        {
            if (Directory.Exists(_path) || File.Exists(Backup))
                throw new IOException("상태 파일 경로를 확인하세요. 이전 백업이 있다면 명시적으로 복구하세요.");
            return null;
        }
        var input = File.OpenRead(_path);
        try
        {
            _generation = SHA256.HashData(input);
            input.Position = 0;
            return input;
        }
        catch { input.Dispose(); throw; }
    }

    private static FileStream Create(string name, FileMode mode = FileMode.CreateNew)
    {
        var options = new FileStreamOptions { Mode = mode, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(name, options);
    }

    private FileStream WriterLock()
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(Recovery);
        else Directory.CreateDirectory(Recovery, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if (File.GetAttributes(Recovery).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("복구 폴더에 연결 경로를 사용할 수 없습니다.");
        return Create(Backup + ".lock", FileMode.OpenOrCreate);
    }

    private static void CopyPrivate(string source, string target)
    {
        using var input = File.OpenRead(source);
        using var copy = Create(target);
        input.CopyTo(copy);
        copy.Flush(true);
    }

    public void Write(Action<Stream> serialize, bool legacy)
    {
        using var writer = WriterLock();
        if (_generation is not null)
        {
            using var current = File.OpenRead(_path);
            if (!_generation.AsSpan().SequenceEqual(SHA256.HashData(current)))
                throw new IOException("다른 실행에서 저장 상태가 변경되었습니다. 다시 열어 주세요.");
        }
        else if (File.Exists(_path) || File.Exists(Backup))
            throw new IOException("저장 파일이 변경되었습니다. 다시 열어 주세요.");

        var temp = Path.Combine(DirectoryPath, $".nflux-{Guid.NewGuid():N}.tmp");
        try
        {
            byte[] next;
            using (var output = Create(temp))
            using (var hash = SHA256.Create())
            {
                using var stream = new CryptoStream(output, hash, CryptoStreamMode.Write, leaveOpen: true);
                serialize(stream);
                stream.FlushFinalBlock();
                output.Flush(true);
                next = hash.Hash!;
            }

            if (legacy) CopyPrivate(_path, _path + $".v1-{Guid.NewGuid():N}.bak");
            if (_generation is null) File.Move(temp, _path);
            else File.Replace(temp, _path, Backup);
            _generation = next;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    // Recovery is explicit. Never downgrade an unknown schema or silently roll back
    // a valid primary. Validate the exact candidate before swapping either file.
    public string? Restore(Action<string> validate)
    {
        using var writer = WriterLock();
        if (!File.Exists(Backup)) throw new IOException("복원할 이전 저장본이 없습니다.");
        string? damaged = null;
        if (File.Exists(_path))
        {
            try
            {
                validate(_path);
                throw new InvalidOperationException("현재 저장 파일이 정상입니다.");
            }
            catch (IOException ex) when (ex.InnerException is JsonException or ArgumentException
                or InvalidOperationException or KeyNotFoundException)
            {
                damaged = Path.Combine(Recovery, Path.GetFileName(_path) + $".damaged-{Guid.NewGuid():N}");
            }
        }

        var temp = Path.Combine(DirectoryPath, $".restore-{Guid.NewGuid():N}.tmp");
        try
        {
            CopyPrivate(Backup, temp);
            validate(temp);
            if (damaged is null) File.Move(temp, _path);
            else File.Replace(temp, _path, damaged);
            return damaged;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
