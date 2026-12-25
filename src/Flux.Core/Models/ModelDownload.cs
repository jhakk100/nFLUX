using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;

namespace Flux.Core.Models;

public sealed partial class ModelCatalog
{
    // No wildcard trust, user-supplied URLs, authentication, cookies, or automatic redirects.
    private static readonly HashSet<string> StorageHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "cas-bridge.xethub.hf.co", "cas-bridge.xethub-eu.hf.co",
        "transfer.xethub.hf.co", "transfer.xethub-eu.hf.co",
        "cdn-lfs.huggingface.co", "cdn-lfs.hf.co", "cdn-lfs-us-1.hf.co", "cdn-lfs-eu-1.hf.co",
        "us.aws.cdn.hf.co", "us.gcp.cdn.hf.co"
    };

    private static Uri Redirect(Uri current, Uri? location, string originPath, string cachePath)
    {
        if (location != null && Uri.TryCreate(current, location, out var next) &&
            next.Scheme == "https" && next.Port == 443 && next.UserInfo.Length == 0 && next.Fragment.Length == 0 &&
            next.AbsoluteUri.Length <= 16384 && next.HostNameType == UriHostNameType.Dns &&
            (StorageHosts.Contains(next.IdnHost) || (next.IdnHost == "huggingface.co" &&
                (next.AbsolutePath == originPath || next.AbsolutePath == cachePath))))
            return next;
        throw new InvalidDataException("허용하지 않은 다운로드 이동 경로입니다.");
    }

    private async Task<(HttpResponseMessage Response, string? Digest)> OpenDownloadAsync(HubModelFile file, CancellationToken ct)
    {
        string path = string.Join("/", file.Path.Split('/').Select(Uri.EscapeDataString));
        var uri = new Uri($"{Hub}/{file.RepoId}/resolve/{file.Revision}/{path}");
        var originPath = uri.AbsolutePath;
        string cachePath = $"/api/resolve-cache/models/{file.RepoId}/{file.Revision}/{path}";
        string? digest = file.Sha256;
        for (int hop = 0; hop <= 4; hop++)
        {
            using var headers = CancellationTokenSource.CreateLinkedTokenSource(ct);
            headers.CancelAfter(TimeSpan.FromSeconds(30));
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            HttpResponseMessage response;
            try
            {
                response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headers.Token)
                    .ConfigureAwait(false);
            }
            catch (IOException) { throw DownloadHttpFailure(null); }
            try
            {
                // A denied/unavailable HTTP response is not a local storage or integrity error.
                // Ignore response bodies/reason phrases and preserve only the numeric status.
                if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.MovedPermanently or HttpStatusCode.Found or
                    HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect))
                {
                    if ((int)response.StatusCode is >= 400 and <= 599)
                        throw DownloadHttpFailure(response.StatusCode);
                    // An unexpected successful/redirect response (e.g. 206 partial content)
                    // remains an invalid response, not an access or storage failure.
                    throw new InvalidDataException("허용되지 않은 다운로드 응답 형식입니다.");
                }
                if (uri.IdnHost == "huggingface.co" && response.Headers.TryGetValues("X-Linked-Etag", out var etags))
                {
                    var linked = etags.FirstOrDefault()?.Trim('"');
                    if (linked is { Length: 64 } && linked.All(char.IsAsciiHexDigit))
                    {
                        if (digest != null && !digest.Equals(linked, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("저장소와 다운로드 체크섬이 서로 다릅니다.");
                        digest = linked;
                    }
                }
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    var metadata = response.Content.Headers;
                    if (metadata.ContentEncoding.Count > 0 || metadata.ContentRange != null ||
                        (metadata.ContentLength is long length && length != file.SizeBytes))
                        throw new InvalidDataException("다운로드할 파일의 크기 또는 형식이 변경되었습니다.");
                    return (response, digest);
                }
                uri = Redirect(uri, response.Headers.Location, originPath, cachePath);
            }
            catch { response.Dispose(); throw; }
            response.Dispose();
        }
        throw new InvalidDataException("다운로드 이동 횟수가 제한을 초과했습니다.");
    }

    // Do not retain transport exceptions: their message/inner exception may include
    // a signed download URL, response content or other request information.
    private static HttpRequestException DownloadHttpFailure(HttpStatusCode? status) => new(status switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "공개 모델 파일 접근 권한을 확인하세요.",
        HttpStatusCode.NotFound => "고정된 모델 파일을 찾지 못했습니다. 저장소를 다시 조회하세요.",
        HttpStatusCode.TooManyRequests => "다운로드 요청 한도에 도달했습니다. 잠시 뒤 다시 시도하세요.",
        _ => "모델 파일을 받지 못했습니다. 연결 상태를 확인하세요."
    }, inner: null, statusCode: status);

    // Read-side IOExceptions belong to the network; writes, flush, move and free-space
    // failures remain local IOExceptions. A clean short body or hash mismatch stays
    // InvalidDataException, and cancellation/timeout is handled by the outer transfer.
    private static async Task<Stream> OpenNetworkStreamAsync(HttpContent content, CancellationToken ct)
    {
        try { return await content.ReadAsStreamAsync(ct).ConfigureAwait(false); }
        catch (IOException) { throw DownloadHttpFailure(null); }
    }

    private static async ValueTask<int> ReadNetworkAsync(Stream stream, Memory<byte> buffer, CancellationToken ct)
    {
        try { return await stream.ReadAsync(buffer, ct).ConfigureAwait(false); }
        catch (IOException) { throw DownloadHttpFailure(null); }
    }

    private void EnsureAvailableSpace(string folder, long remainingBytes)
    {
        if (_freeBytes(folder) < remainingBytes + 64L * 1024 * 1024)
            throw new IOException("모델의 남은 크기와 여유 공간 64 MiB를 확보하세요.");
    }

    private async Task<LocalModel> TransferAsync(string folder, HubModelFile file,
        IProgress<ModelDownloadProgress>? progress, CancellationToken ct)
    {
        long total = file.SizeBytes!.Value;
        var name = Path.GetFileName(file.Path);
        var target = Path.Combine(folder, name);
        var part = $"{target}.{Guid.NewGuid():N}.part";
        void Report(ModelDownloadStage stage, long count)
        {
            try { progress?.Report(new(stage, count, total)); }
            catch (Exception) { /* A UI subscriber must not turn a committed file into a failed transfer. */ }
        }
        Report(ModelDownloadStage.Preparing, 0);
        ct.ThrowIfCancellationRequested();
        ModelLibrary.ValidateFolder(folder);
        if (!Directory.Exists(folder))
        {
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(folder);
            else Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        ModelLibrary.ValidateFolder(folder);
        ModelLibrary.EnsureNew(target);
        EnsureAvailableSpace(folder, total);

        try
        {
            var transfer = await OpenDownloadAsync(file, ct).ConfigureAwait(false);
            using var response = transfer.Response;
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
            idle.CancelAfter(TimeSpan.FromSeconds(60));
            await using var input = await OpenNetworkStreamAsync(response.Content, idle.Token).ConfigureAwait(false);
            using var hash = transfer.Digest != null ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, BufferSize = 1,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan
            };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            idle.Token.ThrowIfCancellationRequested();
            ModelLibrary.ValidateFolder(folder);
            ModelLibrary.EnsureNew(target);
            // Other processes may have consumed storage while the server produced headers.
            EnsureAvailableSpace(folder, total);
            var header = new byte[4];
            await using (var output = new FileStream(part, options))
            {
                var buffer = new byte[128 * 1024];
                var clock = Stopwatch.StartNew();
                var spaceClock = Stopwatch.StartNew();
                long nextSpaceCheck = 0;
                long received = 0;
                Report(ModelDownloadStage.Downloading, 0);
                while (true)
                {
                    idle.Token.ThrowIfCancellationRequested();
                    idle.CancelAfter(TimeSpan.FromSeconds(60));
                    int count = await ReadNetworkAsync(input, buffer.AsMemory(), idle.Token).ConfigureAwait(false);
                    if (count == 0) break;
                    if (received + count > total) throw new InvalidDataException("파일이 표시된 크기보다 큽니다.");
                    // Best-effort reserve check during streaming; this is not a filesystem quota.
                    if (received + count >= nextSpaceCheck || spaceClock.ElapsedMilliseconds >= 1000)
                    {
                        EnsureAvailableSpace(folder, total - received);
                        nextSpaceCheck = received + 64L * 1024 * 1024;
                        spaceClock.Restart();
                    }
                    if (received < header.Length)
                        Buffer.BlockCopy(buffer, 0, header, (int)received, Math.Min(count, header.Length - (int)received));
                    hash?.AppendData(buffer, 0, count);
                    await output.WriteAsync(buffer.AsMemory(0, count), idle.Token).ConfigureAwait(false);
                    received += count;
                    if (clock.ElapsedMilliseconds >= 200 || received == total)
                    {
                        Report(ModelDownloadStage.Downloading, received);
                        clock.Restart();
                    }
                }
                if (received != total || !header.AsSpan().SequenceEqual("GGUF"u8))
                    throw new InvalidDataException("다운로드가 불완전하거나 GGUF 형식이 아닙니다.");
                Report(ModelDownloadStage.Verifying, received);
                idle.Token.ThrowIfCancellationRequested();
                if (hash != null && !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(),
                    Convert.FromHexString(transfer.Digest!)))
                    throw new InvalidDataException("SHA256 검증에 실패했습니다. 임시 파일만 남겼습니다.");
                output.Flush(flushToDisk: true);
            }
            ModelLibrary.ValidateFolder(folder);
            var temporary = new FileInfo(part);
            if (!ModelLibrary.Regular(temporary) || temporary.Length != total)
                throw new IOException("임시 파일이 변경되었습니다.");
            var result = new LocalModel(name, target, total, file.Quantization, temporary.LastWriteTimeUtc);
            ModelLibrary.EnsureNew(target);
            idle.Token.ThrowIfCancellationRequested();
            File.Move(part, target, overwrite: false);
            Report(ModelDownloadStage.Completed, total);
            return result;
        }
        catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        catch (OperationCanceledException) { throw new TimeoutException("모델 다운로드 중 응답 시간이 초과되었습니다."); }
        catch (HttpRequestException ex) { throw DownloadHttpFailure(ex.StatusCode); }
    }
}
