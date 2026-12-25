using System.Collections.Immutable;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Flux.Core.Rooms;

namespace Flux.Core.Sandbox;

public enum ArtifactProposalStatus { None, Rejected, Ready }
public sealed record ArtifactProposedFile(string RelativePath, string Text, long Size, string Sha256);
public sealed record ArtifactProposal(Guid SourceMessageId, int Revision, Guid MemberId, string SourceSha256,
    string Description, ImmutableArray<ArtifactProposedFile> Files);
public sealed record ArtifactProposalParseResult(ArtifactProposalStatus Status, ArtifactProposal? Proposal, string ReasonCode);

/// <summary>Read-only parser of an optional tiny, current-revision public proposal; never authorization.</summary>
public static class ArtifactProposalParser
{
    public const int MaxSourceChars = 6000, MaxProposalFiles = 3, MaxFileBytes = 16 * 1024, MaxTotalBytes = 24 * 1024;
    private const string Fence = "```nflux-artifact";
    public const string PublicModelPrompt = ArtifactModelPrompt.Text;
    internal static readonly UTF8Encoding Utf8 = new(false, true);

    public static ArtifactProposalParseResult Parse(RoomMessage source, int currentRevision)
    {
        ArgumentNullException.ThrowIfNull(source);
        var content = source.Content ?? "";
        if (!content.Contains(Fence, StringComparison.Ordinal)) return new(ArtifactProposalStatus.None, null, "no-proposal");
        if (source.Id == Guid.Empty || currentRevision < 1 || source.Revision != currentRevision ||
            source.Kind is not (RoomMessageKind.Member or RoomMessageKind.ModeratorProposal) ||
            source.MemberId is not Guid member || member == Guid.Empty)
            return Reject("stale-or-not-public-model");
        if (content.Length > MaxSourceChars) return Reject("source-too-large");
        try
        {
            var lines = content.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
            var openings = lines.Select((line,index) => (line,index)).Where(x => x.line.Contains(Fence, StringComparison.Ordinal)).ToArray();
            if (openings.Length != 1 || openings[0].line != Fence) return Reject("exact-fence-required");
            int start = openings[0].index + 1;
            int end = Array.FindIndex(lines, start, line => line == "```");
            if (end <= start) return Reject("missing-fence");
            using var doc = JsonDocument.Parse(string.Join("\n", lines[start..end]), new JsonDocumentOptions
            { AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow, MaxDepth = 8 });
            var root = doc.RootElement;
            if (!Exact(root, "description", "files") || root.GetProperty("description").ValueKind != JsonValueKind.String ||
                root.GetProperty("files").ValueKind != JsonValueKind.Array) return Reject("unknown-or-invalid-fields");
            var description = root.GetProperty("description").GetString() ?? "";
            if (string.IsNullOrWhiteSpace(description) || description.Length > 220 || description.Any(char.IsControl))
                return Reject("invalid-description");
            var rows = root.GetProperty("files");
            if (rows.GetArrayLength() is < 1 or > MaxProposalFiles) return Reject("file-count");
            var files = ImmutableArray.CreateBuilder<ArtifactProposedFile>();
            var nodes = new Dictionary<string,(string Spelling, bool File)>(StringComparer.OrdinalIgnoreCase);
            long total = 0;
            foreach (var row in rows.EnumerateArray())
            {
                if (!Exact(row, "relativePath", "text") || row.GetProperty("relativePath").ValueKind != JsonValueKind.String ||
                    row.GetProperty("text").ValueKind != JsonValueKind.String) return Reject("unknown-or-invalid-file-fields");
                string path = SandboxFiles.Relative(row.GetProperty("relativePath").GetString() ?? "");
                if (!CheckPathNodes(path, nodes)) return Reject("duplicate-or-colliding-path");
                string text = row.GetProperty("text").GetString() ?? "";
                if (text.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t'))) return Reject("invalid-text");
                byte[] bytes = Utf8.GetBytes(text);
                if (bytes.Length > MaxFileBytes || (total += bytes.Length) > MaxTotalBytes) return Reject("text-size");
                files.Add(new(path, text, bytes.LongLength, SandboxFiles.Hash(bytes)));
            }
            return new(ArtifactProposalStatus.Ready,
                new(source.Id, source.Revision, member, SandboxFiles.Hash(Utf8.GetBytes(content)), description, files.ToImmutable()),
                "ready");
        }
        catch (Exception ex) when (ex is JsonException or IOException or ArgumentException or InvalidOperationException)
        { return Reject("invalid-proposal"); }
    }

    private static ArtifactProposalParseResult Reject(string code) => new(ArtifactProposalStatus.Rejected, null, code);
    private static bool Exact(JsonElement obj, params string[] keys)
    {
        if (obj.ValueKind != JsonValueKind.Object) return false;
        var fields = obj.EnumerateObject().Select(p => p.Name).ToArray();
        return fields.Length == keys.Length && fields.Distinct(StringComparer.Ordinal).Count() == keys.Length &&
               keys.All(k => fields.Contains(k, StringComparer.Ordinal));
    }
    private static bool CheckPathNodes(string path, Dictionary<string,(string Spelling, bool File)> seen)
    {
        string prefix = "";
        var parts = path.Split('/');
        for (int i=0;i<parts.Length;i++)
        {
            prefix = prefix.Length == 0 ? parts[i] : prefix + "/" + parts[i];
            bool file = i == parts.Length - 1;
            if (seen.TryGetValue(prefix, out var prior))
            {
                if (prior.Spelling != prefix || prior.File || file) return false;
            }
            else seen.Add(prefix, (prefix,file));
        }
        return true;
    }
}

public sealed record ArtifactPreparationPreview(Guid SourceMessageId, int Revision, string SourceSha256, string Description,
    ImmutableArray<SandboxFile> Files, SandboxRunSpec Generation, SandboxRunSpec Validation, string Fingerprint);
/// <summary>Only the owner-review UI can emit approval for this exact preview.</summary>
public sealed record ArtifactPreparationConsent(ArtifactPreparationPreview Preview, bool Approved);

/// <summary>Private manifest source exists just until the locked sandbox workflow has copied it.</summary>
public sealed class ArtifactPreparedPlan : IDisposable
{
    private readonly string _folder;
    private readonly long _inputSize;
    private bool _disposed;
    internal ArtifactPreparedPlan(ArtifactPreparationPreview preview, string folder, string manifest, long inputSize, string sha)
    {
        _folder = folder; _inputSize = inputSize; Generation = preview.Generation; Validation = preview.Validation;
        ExpectedOutput = preview.Files; Input = new(manifest, "artifact-manifest.json"); ExpectedInputSha256 = sha;
    }
    public SandboxRunSpec Generation { get; }
    public SandboxRunSpec Validation { get; }
    public SandboxInputFile Input { get; }
    public string ExpectedInputSha256 { get; }
    public ImmutableArray<SandboxFile> ExpectedOutput { get; }
    public void VerifyCopiedInput(SandboxSnapshot snapshot)
    {
        var files = snapshot.Input.Files;
        if (files.Length != 1 || files[0].RelativePath != Input.RelativePath || files[0].Size != _inputSize ||
            files[0].Sha256 != ExpectedInputSha256 || snapshot.Input.TotalBytes != _inputSize)
            throw new InvalidOperationException("승인한 입력 매니페스트 복사본과 다릅니다.");
    }
    public void VerifyCandidate(SandboxSnapshot snapshot)
    {
        if (snapshot.Candidate is not { } candidate ||
            !candidate.Files.SequenceEqual(ExpectedOutput) || candidate.TotalBytes != ExpectedOutput.Sum(x => x.Size)
            || candidate.Digest != SandboxFiles.Fingerprint(ExpectedOutput))
            throw new InvalidOperationException("승인한 파일 이름·크기·해시 목록과 생성 결과가 일치하지 않습니다.");
    }
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // Never recursively delete and never delete a path substituted since staging.
        try
        {
            if (File.Exists(Input.SourcePath))
            {
                SandboxFiles.CheckNoLinks(Input.SourcePath);
                if (SandboxFiles.Hash(SandboxFiles.ReadText(Input.SourcePath)) != ExpectedInputSha256) return;
                File.Delete(Input.SourcePath);
            }
            SandboxFiles.CheckNoLinks(_folder);
            if (!Directory.EnumerateFileSystemEntries(_folder).Any()) Directory.Delete(_folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { /* leave changed staging alone */ }
    }
}

/// <summary>Trusted owner UI preparation only. No container is started and no project path is used.</summary>
public static class ArtifactSandboxPreparation
{
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // No source text is interpolated into executable code. All bytes come from the approved JSON data file.
    public const string GeneratorScript = """
import os, json, hashlib, stat
from pathlib import Path, PurePosixPath
root = Path("/output")
manifest = json.loads(Path("/input/artifact-manifest.json").read_text(encoding="utf-8"))
if set(manifest) != {"files"} or not isinstance(manifest["files"], list) or not 1 <= len(manifest["files"]) <= 3:
    raise ValueError("manifest structure")
seen = set()
for row in manifest["files"]:
    if set(row) != {"relativePath","text","size","sha256"}:
        raise ValueError("manifest fields")
    name = row["relativePath"]
    parts = name.split("/")
    if not name or PurePosixPath(name).is_absolute() or len(parts)>8 or any(not p or p.startswith(".") or p.endswith(".") or "\\" in p or ":" in p for p in parts):
        raise ValueError("path")
    if name.casefold() in seen:
        raise ValueError("duplicate")
    seen.add(name.casefold())
    data = row["text"].encode("utf-8")
    if len(data)!=row["size"] or hashlib.sha256(data).hexdigest()!=row["sha256"]:
        raise ValueError("content integrity")
    parent = root
    for part in parts[:-1]:
        parent = parent / part
        parent.mkdir(exist_ok=True)
        if not stat.S_ISDIR(parent.lstat().st_mode):
            raise ValueError("unsafe directory")
    with (parent / parts[-1]).open("xb") as dest:
        dest.write(data)
print("Created approved text files; no generated program executed.")
""";

    // Treat candidate as data. Exact expected metadata is a separate argv JSON value, never executable text.
    public const string ValidatorScript = """
import os, sys, stat, json, ast, hashlib
from pathlib import Path
root = Path("/input")
expected = json.loads(sys.argv[1])
if not isinstance(expected, list) or not 1 <= len(expected) <= 3:
    raise ValueError("expected files")
expected = {row["relativePath"]: row for row in expected}
dirs = set()
for name in expected:
    p = Path(name).parent
    while str(p) != ".":
        dirs.add(p.as_posix())
        p = p.parent
seen = set()
def bad_constant(value):
    raise ValueError("non-standard JSON constant")
for folder, subdirs, files in os.walk(root, followlinks=False):
    for entry in subdirs:
        p = Path(folder) / entry
        if p.relative_to(root).as_posix() not in dirs or not stat.S_ISDIR(p.lstat().st_mode):
            raise ValueError("unexpected directory")
    for entry in files:
        p = Path(folder) / entry
        name = p.relative_to(root).as_posix()
        st = p.lstat()
        if name not in expected or not stat.S_ISREG(st.st_mode) or st.st_nlink != 1:
            raise ValueError("unexpected file")
        row = expected[name]
        if st.st_size != row["size"]:
            raise ValueError("size mismatch")
        data = p.read_bytes()
        if len(data)!=row["size"] or hashlib.sha256(data).hexdigest()!=row["sha256"]:
            raise ValueError("hash mismatch")
        text = data.decode("utf-8")
        if p.suffix.lower()==".py":
            ast.parse(text, filename=name)
        elif p.suffix.lower()==".json":
            json.loads(text, parse_constant=bad_constant)
        seen.add(name)
if seen != set(expected):
    raise ValueError("missing approved file")
print("Exact names, SHA-256 and supported syntax checked; no generated program executed.")
""";

    public static ArtifactPreparationPreview Preview(RoomMessage source, int currentRevision, IReadOnlyList<string> selectedPaths,
        SandboxRuntimeKind runtime, string image, string pythonExecutable, SandboxLimits? limits = null)
    {
        var parsed = ArtifactProposalParser.Parse(source, currentRevision);
        if (parsed.Status != ArtifactProposalStatus.Ready || parsed.Proposal is not { } proposal)
            throw new InvalidOperationException("현재 협업의 유효한 파일 제안이 아닙니다.");
        if (selectedPaths is null || selectedPaths.Count is < 1 or > ArtifactProposalParser.MaxProposalFiles ||
            selectedPaths.Distinct(StringComparer.OrdinalIgnoreCase).Count() != selectedPaths.Count)
            throw new ArgumentException("검토한 파일을 중복 없이 선택하세요.");
        var selected = selectedPaths.Select(path => proposal.Files.SingleOrDefault(x => x.RelativePath == path)
            ?? throw new ArgumentException("제안에 없는 파일입니다.")).OrderBy(x => x.RelativePath, StringComparer.Ordinal)
            .Select(x => new SandboxFile(x.RelativePath, x.Size, x.Sha256)).ToImmutableArray();
        if (string.IsNullOrWhiteSpace(pythonExecutable) || pythonExecutable.Length > 240 ||
            !Regex.IsMatch(pythonExecutable.Split('/').Last(), @"^python(?:3(?:\.\d{1,2})?)?\z"))
            throw new ArgumentException("컨테이너 안의 명시적인 Python 실행 파일 경로가 필요합니다.");
        limits ??= new SandboxLimits();
        string expected = JsonSerializer.Serialize(selected.Select(x => new
            { relativePath = x.RelativePath, size = x.Size, sha256 = x.Sha256 }), Json);
        var generate = new SandboxRunSpec(runtime, image, pythonExecutable, ["-I", "-B", "-S", "-c", GeneratorScript], limits);
        var validate = new SandboxRunSpec(runtime, image, pythonExecutable, ["-I", "-B", "-S", "-c", ValidatorScript, expected], limits);
        SandboxWorkflow.ValidateSpec(generate); SandboxWorkflow.ValidateSpec(validate);
        string fingerprint = SandboxFiles.Fingerprint(new { proposal.SourceMessageId, proposal.Revision, proposal.SourceSha256, proposal.MemberId,
            Selected = selected, Generation = generate, Validation = validate });
        return new(proposal.SourceMessageId, proposal.Revision, proposal.SourceSha256, proposal.Description, selected,
            generate, validate, fingerprint);
    }

    public static ArtifactPreparedPlan Prepare(RoomMessage freshSource, int currentRevision, ArtifactPreparationConsent consent,
        string? stagingRoot = null)
    {
        ArgumentNullException.ThrowIfNull(consent);
        if (!consent.Approved || consent.Preview is not { } approved || approved.Files.IsDefaultOrEmpty ||
            approved.Generation is null || approved.Validation is null)
            throw new InvalidOperationException("사용자 승인이 필요합니다.");
        // Reparse the live source, bind exact revision/message hash and generate the specs again; never trust a supplied script.
        var preview = Preview(freshSource, currentRevision, approved.Files.Select(x => x.RelativePath).ToArray(),
            approved.Generation.Runtime, approved.Generation.Image, approved.Generation.Executable, approved.Generation.Limits);
        if (preview.SourceMessageId != approved.SourceMessageId || preview.Revision != approved.Revision ||
            preview.SourceSha256 != approved.SourceSha256 || preview.Description != approved.Description || preview.Fingerprint != approved.Fingerprint ||
            !preview.Files.SequenceEqual(approved.Files) ||
            SandboxFiles.Fingerprint(preview.Generation) != SandboxFiles.Fingerprint(approved.Generation) ||
            SandboxFiles.Fingerprint(preview.Validation) != SandboxFiles.Fingerprint(approved.Validation))
            throw new InvalidOperationException("파일 제안 또는 승인 내용이 변경되었습니다.");
        var parsed = ArtifactProposalParser.Parse(freshSource, currentRevision).Proposal!;
        var data = JsonSerializer.SerializeToUtf8Bytes(new
        {
            files = preview.Files.Select(file =>
            {
                var item = parsed.Files.Single(x => x.RelativePath == file.RelativePath);
                return new { relativePath = item.RelativePath, text = item.Text, size = item.Size, sha256 = item.Sha256 };
            })
        }, Json);
        if (data.Length > SandboxFiles.MaxFileBytes) throw new IOException("매니페스트 크기 제한 초과.");

        stagingRoot ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FLUX2", "ArtifactProposals");
        if (!SandboxFiles.IsLocalAbsolutePath(stagingRoot)) throw new ArgumentException("개인 작업 저장 위치는 로컬 절대 경로여야 합니다.");
        string root = Path.GetFullPath(stagingRoot);
        SandboxFiles.CheckNoLinks(root, allowMissingLeaf: true);
        Directory.CreateDirectory(root);
        SandboxFiles.CheckNoLinks(root);
        string folder = Path.Combine(root, Guid.NewGuid().ToString("N"));
        if (Directory.Exists(folder) || File.Exists(folder)) throw new IOException("작업 폴더 ID 충돌.");
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(folder);
        else Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        SandboxFiles.CheckNoLinks(folder);
        string manifest = Path.Combine(folder, "artifact-manifest.json");
        try
        {
            SandboxFiles.WriteNew(manifest, data);
            if (!SandboxFiles.ReadText(manifest).AsSpan().SequenceEqual(data)) throw new IOException("매니페스트 저장 확인 실패.");
            return new ArtifactPreparedPlan(preview, folder, manifest, data.LongLength, SandboxFiles.Hash(data));
        }
        catch
        {
            // The folder and file were newly created here; never recurse into user files.
            try
            {
                SandboxFiles.CheckNoLinks(folder);
                if (File.Exists(manifest) && SandboxFiles.Hash(SandboxFiles.ReadText(manifest)) == SandboxFiles.Hash(data)) File.Delete(manifest);
                if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
            }
            catch (IOException) { }
            throw;
        }
    }
}
