namespace Flux.Core.Models;

public sealed partial class ModelCatalog : IMlxReferenceCatalog
{
    private sealed record Reference(Guid Id, LocalMlxBundle Bundle, MlxReferenceFiles.Stamp[] Files, string[] Digests)
    {
        public CancellationTokenSource Revoked { get; } = new();
        public volatile bool ContentChanged;
    }

    private static readonly StringComparer ReferencePaths = OperatingSystem.IsLinux()
        ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
    private readonly Dictionary<Guid, Reference> _references = new();
    private readonly SemaphoreSlim _referenceReads = new(1, 1);
    private long _revocationVersion;

    // Caller holds _gate. Never hold it during filesystem reads.
    private Reference? FindReference(string path) =>
        _references.Values.FirstOrDefault(r => ReferencePaths.Equals(r.Bundle.FullPath, path));

    private static void CheckConsent(bool userApproved)
    {
        if (!userApproved) throw new UnauthorizedAccessException("선택한 MLX 참조 작업에 사용자 승인이 필요합니다.");
    }

    private void CheckImport(string path)
    {
        var name = Path.GetFileName(path);
        if (name.StartsWith("mlx-", StringComparison.Ordinal) && name.EndsWith(".mlx", StringComparison.Ordinal)
            && ReferencePaths.Equals(Path.GetDirectoryName(path), Path.TrimEndingDirectorySeparator(_folder)))
            throw new InvalidOperationException("이미 보관함에서 관리하는 경로입니다.");
        if (_references.Count >= 64) throw new InvalidOperationException("기존 MLX 참조를 먼저 해제하세요.");
    }

    public async Task<LocalMlxBundle> ImportLocalMlxAsync(string directory, bool userApproved = false,
        CancellationToken ct = default)
    {
        CheckConsent(userApproved);
        ct.ThrowIfCancellationRequested();
        (long Folder, long Revocation) version;
        lock (_gate) version = (_folderVersion, _revocationVersion);
        var path = await Task.Run(() => MlxReferenceFiles.LocalPath(directory), ct).ConfigureAwait(false);
        Reference? existing;
        lock (_gate)
        {
            existing = FindReference(path);
            if (existing == null) CheckImport(path);
        }
        // A duplicate import never silently accepts changed contents.
        if (existing != null) return await ResolveLocalMlxAsync(existing.Id, userApproved, ct).ConfigureAwait(false);
        var candidate = await ReadReferenceAsync(path, null, ct).ConfigureAwait(false);
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            if ((_folderVersion, _revocationVersion) != version || FindReference(path) != null)
                throw new InvalidOperationException("보관함 또는 참조가 변경되었습니다. 목록을 다시 확인하세요.");
            CheckImport(path);
            _references.Add(candidate.Id, candidate);
            return candidate.Bundle;
        }
    }

    public async Task<LocalMlxBundle> ResolveLocalMlxAsync(Guid referenceId, bool userApproved = false,
        CancellationToken ct = default)
    {
        CheckConsent(userApproved);
        ct.ThrowIfCancellationRequested();
        Reference reference;
        CancellationTokenSource linked;
        lock (_gate)
        {
            reference = _references.GetValueOrDefault(referenceId)
                ?? throw new InvalidOperationException("유효한 MLX 참조를 다시 선택하세요.");
            linked = CancellationTokenSource.CreateLinkedTokenSource(ct, reference.Revoked.Token);
        }
        using (linked)
        {
            var result = await ReadReferenceAsync(reference.Bundle.FullPath, reference, linked.Token)
                .ConfigureAwait(false);
            lock (_gate)
            {
                linked.Token.ThrowIfCancellationRequested();
                if (!_references.ContainsKey(referenceId)) throw new InvalidOperationException("해제된 MLX 참조입니다.");
                return result.Bundle;
            }
        }
    }

    private async Task<Reference> ReadReferenceAsync(string path, Reference? expected, CancellationToken ct)
    {
        await _referenceReads.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                if (expected?.ContentChanged == true) throw MlxReferenceFiles.Changed();
                var files = MlxReferenceFiles.Inspect(path, ct);
                if (expected != null && !files.SequenceEqual(expected.Files)) throw MlxReferenceFiles.Changed();
                var bundle = MlxLibrary.Validate(path, ct);
                // Reuse the launcher's stricter file and custom-code policy, without creating an engine.
                ct.ThrowIfCancellationRequested();
                try { Connections.MlxLmAdapter.ModelDirectory(path); }
                catch (Exception e) when (MlxValidation.Malformed(e)) { throw MlxLayout.Unsupported(); }
                var digests = MlxReferenceFiles.Digests(path, files, ct);
                if (expected != null && !digests.SequenceEqual(expected.Digests))
                {
                    expected.ContentChanged = true;
                    throw MlxReferenceFiles.Changed();
                }
                if (!files.SequenceEqual(MlxReferenceFiles.Inspect(path, ct))) throw MlxReferenceFiles.Changed();
                ct.ThrowIfCancellationRequested();
                if (expected != null) return expected;
                var id = Guid.NewGuid();
                return new Reference(id, bundle with { ReferenceId = id }, files, digests);
            }, ct).ConfigureAwait(false);
        }
        finally { _referenceReads.Release(); }
    }

    public bool RemoveLocalMlxReference(Guid referenceId, bool userApproved = false)
    {
        CheckConsent(userApproved);
        Reference? reference;
        lock (_gate)
        {
            if (!_references.Remove(referenceId, out reference)) return false;
            _revocationVersion++;
        }
        reference.Revoked.Cancel();
        reference.Revoked.Dispose();
        return true;
    }

    private LocalMlxBundle[] ListMlxWithReferences(CancellationToken ct)
    {
        string folder;
        Reference[] snapshot;
        lock (_gate)
        {
            folder = _folder;
            snapshot = _references.Values.ToArray();
        }
        var paths = snapshot.Select(r => r.Bundle.FullPath).ToHashSet(ReferencePaths);
        var managed = MlxLibrary.List(folder, ct, paths);
        if (snapshot.Length == 0) return managed;
        var external = new List<LocalMlxBundle>();
        foreach (var item in snapshot)
        {
            ct.ThrowIfCancellationRequested();
            lock (_gate) if (!_references.ContainsKey(item.Id)) continue;
            bool current;
            try { current = !item.ContentChanged && item.Files.SequenceEqual(MlxReferenceFiles.Inspect(item.Bundle.FullPath, ct)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
                or InvalidDataException or NotSupportedException) { current = false; }
            external.Add(current ? item.Bundle : new LocalMlxBundle(item.Bundle.FullPath, MlxBundleState.Invalid,
                0, null, Array.Empty<MlxBundleFile>()) { ReferenceId = item.Id });
        }
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            return managed.Concat(external.Where(b => _references.ContainsKey(b.ReferenceId!.Value)))
                .OrderBy(b => b.FullPath, StringComparer.Ordinal).ToArray();
        }
    }
}
