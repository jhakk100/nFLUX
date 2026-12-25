using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace Flux.Core.Models;

public sealed partial class ModelCatalog : IMlxCatalog
{
    private readonly ConditionalWeakTable<MlxManifest, Selection> _mlxIssued = new();

    public async Task<MlxManifest> GetMlxManifestAsync(string repoId, string revision, CancellationToken ct = default)
    {
        if (!HubMetadata.RepoId(repoId) || revision is not { Length: 40 or 64 } || !revision.All(char.IsAsciiHexDigit))
            throw new ArgumentException("저장소와 고정 커밋을 확인하세요.");
        long version;
        lock (_gate) version = _folderVersion;
        using var doc = await MetadataAsync($"{Hub}/api/models/{repoId}/revision/{revision}?blobs=true", ct)
            .ConfigureAwait(false);
        MlxManifest manifest;
        try { manifest = MlxLayout.Manifest(doc.RootElement, repoId, revision); }
        catch (Exception ex) when (MlxValidation.Malformed(ex)) { throw MlxLayout.Unsupported(); }
        ct.ThrowIfCancellationRequested();
        _mlxIssued.Add(manifest, new(version));
        return manifest;
    }

    public Task<LocalMlxBundle[]> ListLocalMlxAsync(CancellationToken ct = default)
    {
        return Task.Run(() => ListMlxWithReferences(ct), ct);
    }

    public Task<LocalMlxBundle> ValidateLocalMlxAsync(string directory, bool userApproved = false,
        CancellationToken ct = default)
    {
        if (!userApproved) throw new UnauthorizedAccessException("선택한 로컬 폴더의 검사 승인이 필요합니다.");
        ct.ThrowIfCancellationRequested();
        if (Path.IsPathFullyQualified(directory) && ProjectFolder.IsStoredPath(directory))
        {
            var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            lock (_gate)
            {
                if (FindReference(path) is { } reference)
                    return ResolveLocalMlxAsync(reference.Id, userApproved, ct);
            }
        }
        return Task.Run(() => MlxLibrary.Validate(directory, ct), ct);
    }

    public async Task<LocalMlxBundle> DownloadMlxAsync(MlxManifest manifest, bool userApproved = false,
        IProgress<ModelDownloadProgress>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ct.ThrowIfCancellationRequested();
        string folder;
        lock (_gate)
        {
            if (!userApproved || !_mlxIssued.TryGetValue(manifest, out var grant) || grant.FolderVersion != _folderVersion)
                throw new UnauthorizedAccessException("현재 보관함, 저장소, 커밋과 전체 파일 목록을 다시 확인하고 승인하세요.");
            if (_downloading) throw new InvalidOperationException("현재 다운로드가 끝난 뒤 다시 시도하세요.");
            _downloading = true;
            folder = _folder;
        }
        try
        {
            return await Task.Run(() => TransferMlxAsync(folder, manifest, progress, ct), ct).ConfigureAwait(false);
        }
        catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        catch (OperationCanceledException) { throw new TimeoutException("MLX 다운로드 시간이 초과되었습니다."); }
        catch (HttpRequestException ex) { throw DownloadHttpFailure(ex.StatusCode); }
        finally { lock (_gate) _downloading = false; }
    }

    private async Task<LocalMlxBundle> TransferMlxAsync(string folder, MlxManifest manifest,
        IProgress<ModelDownloadProgress>? progress, CancellationToken ct)
    {
        long total = manifest.TotalBytes, received = 0;
        void Report(ModelDownloadStage stage, long count)
        {
            try { progress?.Report(new(stage, count, total)); }
            catch (Exception) { /* A UI subscriber cannot change the result of a commit. */ }
        }

        Report(ModelDownloadStage.Preparing, 0);
        ct.ThrowIfCancellationRequested();
        folder = ModelLibrary.ValidateFolder(folder);
        CreateDirectory(folder);
        var target = Path.Combine(folder, manifest.DirectoryName);
        var part = $"{target}.{Guid.NewGuid():N}.part";
        MlxLibrary.EnsureNew(target);
        MlxLibrary.EnsureNew(part);
        const long reserve = 64L << 20;
        void EnsureSpace()
        {
            if (_freeBytes(folder) < total - received + reserve)
                throw new IOException("모델의 남은 크기와 여유 공간 64 MiB가 필요합니다.");
        }
        EnsureSpace();
        ct.ThrowIfCancellationRequested();
        CreateDirectory(part);

        var validator = new MlxValidation(manifest.ModelType, manifest.Files);
        var verified = new List<MlxBundleFile>();
        var timestamps = new Dictionary<string, DateTime>();
        var buffer = new byte[128 * 1024];
        var clock = Stopwatch.StartNew();
        foreach (var file in manifest.Files)
        {
            ct.ThrowIfCancellationRequested();
            ModelLibrary.ValidateFolder(part);
            EnsureSpace();
            var path = Path.Combine(part, file.Path);
            MlxLibrary.EnsureNew(path);
            var source = new HubModelFile(manifest.RepoId, manifest.Revision, file.Path, file.SizeBytes,
                null, file.Sha256, ModelFormat.Mlx, false, "MLX 묶음 전용 파일입니다.");
            var transfer = await OpenDownloadAsync(source, ct).ConfigureAwait(false);
            using var response = transfer.Response;
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
            idle.CancelAfter(TimeSpan.FromSeconds(60));
            await using var input = await OpenNetworkStreamAsync(response.Content, idle.Token).ConfigureAwait(false);
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, BufferSize = 1,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan
            };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            ModelLibrary.ValidateFolder(part);
            MlxLibrary.EnsureNew(path);
            idle.Token.ThrowIfCancellationRequested();
            // Storage may have changed while waiting on a remote response. Recheck before
            // creating a file and during long shard downloads (best effort, not a filesystem quota).
            EnsureSpace();
            await using (var output = new FileStream(path, options))
            {
                long written = 0, nextSpaceCheck = received;
                var spaceClock = Stopwatch.StartNew();
                while (true)
                {
                    idle.Token.ThrowIfCancellationRequested();
                    idle.CancelAfter(TimeSpan.FromSeconds(60));
                    int count = await ReadNetworkAsync(input, buffer.AsMemory(), idle.Token).ConfigureAwait(false);
                    if (count == 0) break;
                    if (written + count > file.SizeBytes) throw MlxLayout.Unsupported();
                    if (received + count >= nextSpaceCheck || spaceClock.ElapsedMilliseconds >= 1000)
                    {
                        EnsureSpace();
                        nextSpaceCheck = received + (64L << 20);
                        spaceClock.Restart();
                    }
                    await output.WriteAsync(buffer.AsMemory(0, count), idle.Token).ConfigureAwait(false);
                    written += count;
                    received += count;
                    if (clock.ElapsedMilliseconds >= 200 || received == total)
                    {
                        Report(ModelDownloadStage.Downloading, received);
                        clock.Restart();
                    }
                }
                if (written != file.SizeBytes) throw MlxLayout.Unsupported();
                output.Flush(flushToDisk: true);
            }
            idle.Token.ThrowIfCancellationRequested();
            ModelLibrary.ValidateFolder(part);
            var info = new FileInfo(path);
            if (!ModelLibrary.Regular(info) || info.Length != file.SizeBytes) throw MlxLayout.Unsupported();
            timestamps.Add(file.Path, info.LastWriteTimeUtc);
            if (transfer.Digest is { } sha)
            {
                await using var disk = info.OpenRead();
                var actual = await SHA256.HashDataAsync(disk, ct).ConfigureAwait(false);
                if (!CryptographicOperations.FixedTimeEquals(actual, Convert.FromHexString(sha)))
                    throw new InvalidDataException("MLX 파일의 SHA256이 일치하지 않습니다.");
            }
            try { validator.Read(part, file, ct); }
            catch (Exception ex) when (MlxValidation.Malformed(ex)) { throw MlxLayout.Unsupported(); }
            verified.Add(file with { Sha256 = transfer.Digest?.ToLowerInvariant() });
        }

        Report(ModelDownloadStage.Verifying, received);
        ct.ThrowIfCancellationRequested();
        var family = validator.Finish();
        var actualFiles = MlxLayout.Files(MlxLibrary.Entries(part, false, ct));
        if (received != total || actualFiles.Count != verified.Count ||
            actualFiles.Where((f, i) => f.Path != verified[i].Path || f.SizeBytes != verified[i].SizeBytes ||
                File.GetLastWriteTimeUtc(Path.Combine(part, f.Path)) != timestamps[f.Path]).Any())
            throw new IOException("검증 중 MLX 파일 목록이 변경되었습니다.");
        MlxLibrary.EnsureNew(target);
        ct.ThrowIfCancellationRequested();
        Directory.Move(part, target);
        Report(ModelDownloadStage.Completed, total);
        return new(target, MlxBundleState.Complete, total, family, verified.AsReadOnly());

        static void CreateDirectory(string path)
        {
            ModelLibrary.ValidateFolder(path);
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
            else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            ModelLibrary.ValidateFolder(path);
        }
    }
}
