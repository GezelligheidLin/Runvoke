using System.Reflection;
using System.Text.Json;
using System.Security.Cryptography;
using System.Diagnostics;

namespace Runvoke.WinUI.Core;

public sealed record UpdateInfo(string Version, string Notes, Uri DownloadUri, bool Preview, string? Sha256 = null, string? Signature = null);
public sealed record UpdateDownloadProgress(long Received, long? Total);

public sealed class UpdateService
{
    private const string StableEndpoint = "https://runvoke-updates.oss-cn-shanghai.aliyuncs.com/runvoke/latest-native.json";
    private const string PreviewEndpoint = "https://runvoke-updates.oss-cn-shanghai.aliyuncs.com/runvoke/latest-native-prerelease.json";
    private const string AllowedDownloadHost = "runvoke-updates.oss-cn-shanghai.aliyuncs.com";
    internal const long MaximumPackageBytes = 256L * 1024 * 1024;
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(10);
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = Timeout.InfiniteTimeSpan };
    private readonly HttpClient _client;
    private readonly string _publicKey;
    private readonly string _temporaryRoot;
    private readonly long _maximumBytes;
    private readonly TimeSpan _downloadTimeout;
    private readonly ConcurrentDictionary<string, string> _prepared = new(StringComparer.OrdinalIgnoreCase);

    public UpdateService() : this(Client, MinisignVerifier.UpdaterPublicKey,
        Path.Combine(Path.GetTempPath(), "Runvoke", "updates"), MaximumPackageBytes, DownloadTimeout) { }

    // Tests inject transport, independent keys and small limits without changing production trust policy.
    internal UpdateService(HttpClient client, string publicKey, string temporaryRoot, long maximumBytes, TimeSpan downloadTimeout)
    {
        _client = client;
        _publicKey = publicKey;
        _temporaryRoot = temporaryRoot;
        _maximumBytes = maximumBytes;
        _downloadTimeout = downloadTimeout;
    }

    public async Task<UpdateInfo?> CheckAsync(bool preview, CancellationToken cancellationToken = default)
    {
        var stable = await CheckEndpointAsync(StableEndpoint, false, cancellationToken);
        if (!preview) return stable;
        var prerelease = await CheckEndpointAsync(PreviewEndpoint, true, cancellationToken);
        if (stable is null) return prerelease;
        if (prerelease is null) return stable;
        return CompareVersions(prerelease.Version, stable.Version) > 0 ? prerelease : stable;
    }

    private async Task<UpdateInfo?> CheckEndpointAsync(string endpoint, bool preview, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        cancellationToken = deadline.Token;
        using var response = await GetResponseAsync(new Uri(endpoint), false, cancellationToken);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.NoContent) return null;
        response.EnsureSuccessStatusCode();
        var manifest = await ReadBoundedAsync(response.Content, 1024 * 1024, cancellationToken);
        using var document = JsonDocument.Parse(manifest);
        var root = document.RootElement;
        var version = root.TryGetProperty("version", out var versionValue) ? versionValue.GetString() : null;
        if (string.IsNullOrWhiteSpace(version)) throw new InvalidOperationException("更新清单缺少版本号。");
        var notes = root.TryGetProperty("notes", out var notesValue) ? notesValue.GetString() ?? string.Empty : string.Empty;
        var platform = ReadPlatform(root);
        var url = platform.Url;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var download))
            throw new InvalidOperationException("更新包地址无效。");
        ValidateUri(download, true);
        var sha256 = root.TryGetProperty("sha256", out var hashValue) ? hashValue.GetString() : platform.Sha256;
        var signature = root.TryGetProperty("signature", out var signatureValue)
            ? signatureValue.GetString()
            : platform.Signature;
        if (CompareVersions(version, CurrentVersion) <= 0) return null;
        return new UpdateInfo(version, notes, download, preview, sha256, signature);
    }

    private static int CompareVersions(string left, string right)
    {
        static (int[] Core, string[] Pre) Parse(string value)
        {
            var normalized = value.Trim().TrimStart('v', 'V');
            var split = normalized.Split('-', 2, StringSplitOptions.None);
            var core = split[0].Split('.', StringSplitOptions.RemoveEmptyEntries)
                .Select(part => int.TryParse(part, out var parsed) ? parsed : 0)
                .Concat(new[] { 0, 0, 0 })
                .Take(3)
                .ToArray();
            var pre = split.Length == 1
                ? Array.Empty<string>()
                : split[1].Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return (core, pre);
        }

        var a = Parse(left);
        var b = Parse(right);
        for (var index = 0; index < 3; index++)
        {
            var comparison = a.Core[index].CompareTo(b.Core[index]);
            if (comparison != 0) return comparison;
        }
        if (a.Pre.Length == 0 && b.Pre.Length > 0) return 1;
        if (a.Pre.Length > 0 && b.Pre.Length == 0) return -1;
        for (var index = 0; index < Math.Max(a.Pre.Length, b.Pre.Length); index++)
        {
            if (index >= a.Pre.Length) return -1;
            if (index >= b.Pre.Length) return 1;
            var leftPart = a.Pre[index];
            var rightPart = b.Pre[index];
            if (int.TryParse(leftPart, out var leftNumber) && int.TryParse(rightPart, out var rightNumber))
            {
                var comparison = leftNumber.CompareTo(rightNumber);
                if (comparison != 0) return comparison;
            }
            else
            {
                var comparison = string.Compare(leftPart, rightPart, StringComparison.OrdinalIgnoreCase);
                if (comparison != 0) return comparison;
            }
        }
        return 0;
    }

    public static string CurrentVersion
    {
        get
        {
            var informational = typeof(UpdateService).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(informational))
            {
                var metadata = informational.IndexOf('+');
                return (metadata >= 0 ? informational[..metadata] : informational).Trim();
            }
            return typeof(UpdateService).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        }
    }

    public Task<string> DownloadAndPrepareAsync(UpdateInfo update, CancellationToken cancellationToken = default) =>
        DownloadAndPrepareAsync(update, null, cancellationToken);

    public async Task<string> DownloadAndPrepareAsync(UpdateInfo update, IProgress<UpdateDownloadProgress>? progress, CancellationToken cancellationToken = default)
    {
        ValidateUri(update.DownloadUri, true);
        if (string.IsNullOrWhiteSpace(update.Sha256))
            throw new InvalidOperationException("更新清单缺少 SHA-256 摘要，已阻止安装。");
        if (string.IsNullOrWhiteSpace(update.Signature) || update.Signature.Length > MinisignVerifier.MaxEncodedTextLength)
            throw new InvalidOperationException("更新清单缺少有效安装包签名，已阻止安装。");
        var expectedHash = update.Sha256.Trim();
        if (expectedHash.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) expectedHash = expectedHash[7..].Trim();
        if (expectedHash.Length != 64 || expectedHash.Any(value => !Uri.IsHexDigit(value)))
            throw new InvalidOperationException("更新清单 SHA-256 摘要格式无效。");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_downloadTimeout);
        var token = deadline.Token;
        Directory.CreateDirectory(_temporaryRoot);
        var directory = Directory.CreateDirectory(Path.Combine(Path.GetFullPath(_temporaryRoot),
            "download-" + Guid.NewGuid().ToString("N"))).FullName;
        var path = Path.Combine(directory, "Runvoke-update.exe");
        try
        {
            using var response = await GetResponseAsync(update.DownloadUri, true, token);
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength;
            if (total is > 0 && total > _maximumBytes) throw new InvalidDataException("更新包超过允许大小。");
            await using (var source = await response.Content.ReadAsStreamAsync(token))
            await using (var target = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var buffer = new byte[64 * 1024];
                long received = 0;
                using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                while (true)
                {
                    var count = await source.ReadAsync(buffer.AsMemory(), token);
                    if (count == 0) break;
                    if (count > _maximumBytes - received) throw new InvalidDataException("更新包超过允许大小。");
                    received += count;
                    await target.WriteAsync(buffer.AsMemory(0, count), token);
                    sha256.AppendData(buffer, 0, count);
                    progress?.Report(new UpdateDownloadProgress(received, total));
                }
                if (received == 0 || (total.HasValue && total.Value != received))
                    throw new InvalidDataException("更新包下载不完整。");
                var hash = sha256.GetHashAndReset();
                if (!CryptographicOperations.FixedTimeEquals(hash, Convert.FromHexString(expectedHash)))
                    throw new CryptographicException("更新包 SHA-256 校验失败，已阻止安装。");
                await target.FlushAsync(token);
                target.Position = 0;
                await MinisignVerifier.VerifyAsync(target, update.Signature, _publicKey, _maximumBytes, token);
                token.ThrowIfCancellationRequested();
                _prepared[path] = Convert.ToHexString(hash);
            }
            return path;
        }
        catch
        {
            _prepared.TryRemove(path, out _);
            try { Directory.Delete(directory, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    public void LaunchInstaller(string packagePath)
    {
        var path = Path.GetFullPath(packagePath);
        if (!_prepared.TryGetValue(path, out var expectedHash))
            throw new InvalidOperationException("更新包尚未通过下载与签名校验。");
        // Keep a read lock through CreateProcess so the verified file cannot be changed/replaced at launch.
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(file), Convert.FromHexString(expectedHash)))
            throw new CryptographicException("更新包在校验后发生变化，已阻止安装。");
        using var process = Process.Start(CreateInstallerStartInfo(path))
            ?? throw new InvalidOperationException("无法启动更新安装器。");
        _prepared.TryRemove(path, out _);
    }

    internal static ProcessStartInfo CreateInstallerStartInfo(string packagePath)
    {
        if (!Path.IsPathFullyQualified(packagePath) ||
            !string.Equals(Path.GetExtension(packagePath), ".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("更新安装器必须是绝对路径的 EXE 文件。");
        // NSIS contract: /UPDATE skips the wizard and inherits HKCU\\Software\\Runvoke\\Native InstallDir.
        // Its helper must wait for this process handle to signal exit; it must never kill the process.
        var start = new ProcessStartInfo { FileName = packagePath, UseShellExecute = false };
        start.ArgumentList.Add("/UPDATE");
        start.ArgumentList.Add($"/WAITPID={Environment.ProcessId}");
        return start;
    }

    private static void ValidateUri(Uri uri, bool executable)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort ||
            !string.Equals(uri.Host, AllowedDownloadHost, StringComparison.OrdinalIgnoreCase) ||
            uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 ||
            (executable && !uri.AbsolutePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("更新包地址必须是受支持 OSS 主机上的 HTTPS EXE 地址。");
    }

    private async Task<HttpResponseMessage> GetResponseAsync(Uri uri, bool executable, CancellationToken token)
    {
        for (var redirects = 0; ; redirects++)
        {
            ValidateUri(uri, executable);
            var response = await _client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token);
            try
            {
                // Also fail closed if a supplied handler unexpectedly followed a redirect.
                if (response.RequestMessage?.RequestUri is { } actual) ValidateUri(actual, executable);
                if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
                {
                    if (redirects >= 5 || response.Headers.Location is not { } location)
                        throw new HttpRequestException("更新下载重定向无效或次数过多。");
                    var next = new Uri(uri, location);
                    ValidateUri(next, executable);
                    uri = next;
                    response.Dispose();
                    continue;
                }
                if ((int)response.StatusCode is >= 300 and < 400)
                    throw new HttpRequestException("不支持的更新下载重定向。");
                return response;
            }
            catch { response.Dispose(); throw; }
        }
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpContent content, int limit, CancellationToken token)
    {
        if (content.Headers.ContentLength > limit) throw new InvalidDataException("更新清单超过允许大小。");
        await using var source = await content.ReadAsStreamAsync(token);
        using var target = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var count = await source.ReadAsync(buffer.AsMemory(), token);
            if (count == 0) return target.ToArray();
            if (count > limit - target.Length) throw new InvalidDataException("更新清单超过允许大小。");
            target.Write(buffer, 0, count);
        }
    }

    private static (string? Url, string? Signature, string? Sha256) ReadPlatform(JsonElement root)
    {
        if (root.TryGetProperty("url", out var direct))
            return (direct.GetString(), root.TryGetProperty("signature", out var signature) ? signature.GetString() : null,
                root.TryGetProperty("sha256", out var hash) ? hash.GetString() : null);
        if (!root.TryGetProperty("platforms", out var platforms)) return (null, null, null);
        foreach (var key in new[] { "windows-x86_64", "windows-x64", "x86_64-pc-windows-msvc", "windows" })
            if (platforms.TryGetProperty(key, out var preferred) && preferred.TryGetProperty("url", out var preferredUrl))
                return (preferredUrl.GetString(), preferred.TryGetProperty("signature", out var signature) ? signature.GetString() : null,
                    preferred.TryGetProperty("sha256", out var hash) ? hash.GetString() : null);
        foreach (var property in platforms.EnumerateObject())
            if (property.Value.TryGetProperty("url", out var value))
                return (value.GetString(), property.Value.TryGetProperty("signature", out var signature) ? signature.GetString() : null,
                    property.Value.TryGetProperty("sha256", out var hash) ? hash.GetString() : null);
        return (null, null, null);
    }
}
