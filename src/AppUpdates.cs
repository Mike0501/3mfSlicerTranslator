using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace Translator;

internal sealed record UpdatePackage(Uri Url, long Size, string Sha256);
internal sealed record AppRelease(Version Version, UpdatePackage? Package);

internal static class AppUpdates
{
    private const string Repository = "Mike0501/3mfSlicerTranslator";
    private static readonly Uri LatestReleaseApi = new($"https://api.github.com/repos/{Repository}/releases/latest");
    internal static readonly Uri ReleasesPage = new($"https://github.com/{Repository}/releases/latest");
    internal static Version InstalledVersion { get; } = DisplayVersion(typeof(AppUpdates).Assembly.GetName().Version!);
    internal static bool CanInstall => string.IsNullOrEmpty(typeof(AppUpdates).Assembly.Location) &&
        string.Equals(Path.GetFileName(Environment.ProcessPath), "3MFTranslator.exe", StringComparison.OrdinalIgnoreCase);
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(12),
        MaxResponseContentBufferSize = 512 * 1024
    };
    private static readonly HttpClient Downloads = new(new HttpClientHandler { AllowAutoRedirect = false });
    private const long MaxPackageSize = 256L * 1024 * 1024;

    internal static async Task<AppRelease> CheckLatestRelease(CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApi);
        request.Headers.UserAgent.ParseAdd($"3mfSlicerTranslator/{InstalledVersion}");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");

        using HttpResponseMessage response = await Client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using Stream content = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using JsonDocument release = await JsonDocument.ParseAsync(content, cancellationToken: cancellationToken).ConfigureAwait(false);
        return ReadRelease(release.RootElement);
    }

    internal static AppRelease ReadRelease(JsonElement release)
    {
        Version version = ReadReleaseVersion(release);
        string name = $"3mfSlicerTranslator-{version}-win-x64.zip";
        if (!release.TryGetProperty("assets", out JsonElement assets) || assets.ValueKind != JsonValueKind.Array)
            return new(version, null);

        string tag = release.GetProperty("tag_name").GetString()!;
        var url = new Uri($"https://github.com/{Repository}/releases/download/{Uri.EscapeDataString(tag)}/{name}");
        foreach (JsonElement asset in assets.EnumerateArray())
        {
            if (asset.ValueKind != JsonValueKind.Object || Property(asset, "name") != name ||
                Property(asset, "state") != "uploaded" || Property(asset, "browser_download_url") != url.AbsoluteUri ||
                !asset.TryGetProperty("size", out JsonElement sizeNode) || sizeNode.ValueKind != JsonValueKind.Number ||
                !sizeNode.TryGetInt64(out long size) || size is <= 0 or > MaxPackageSize ||
                Property(asset, "digest") is not { Length: 71 } digest ||
                !digest.StartsWith("sha256:", StringComparison.Ordinal) || !digest[7..].All(Uri.IsHexDigit))
                continue;
            return new(version, new UpdatePackage(url, size, digest[7..]));
        }
        return new(version, null);
    }

    private static string? Property(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    internal static async Task DownloadExecutable(AppRelease release, string directory, IProgress<int> progress, CancellationToken cancellationToken)
    {
        UpdatePackage package = release.Package ?? throw new InvalidDataException("No verified release package is available.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        string zip = Path.Combine(directory, "package.zip");
        using (HttpResponseMessage response = await OpenDownload(package.Url, timeout.Token).ConfigureAwait(false))
        {
            if (response.Content.Headers.ContentLength is long length && length != package.Size)
                throw new InvalidDataException("Unexpected update download size.");
            using Stream input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            await using var output = new FileStream(zip, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await CopyAndVerify(input, output, package.Size, hash, progress, timeout.Token).ConfigureAwait(false);
            if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(package.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The downloaded update checksum did not match.");
        }
        await ExtractExecutable(zip, Path.Combine(directory, UpdateInstaller.StagedExecutable), release.Version, timeout.Token).ConfigureAwait(false);
        File.Delete(zip);
    }

    private static async Task<HttpResponseMessage> OpenDownload(Uri url, CancellationToken cancellationToken)
    {
        for (int redirects = 0; redirects <= 3; redirects++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd($"3mfSlicerTranslator/{InstalledVersion}");
            HttpResponseMessage response = await Downloads.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
                return response;
            using (response)
            {
                if (response.StatusCode is not (HttpStatusCode.Found or HttpStatusCode.MovedPermanently or
                    HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect) ||
                    response.Headers.Location is not { IsAbsoluteUri: true } location ||
                    location.Scheme != Uri.UriSchemeHttps || !location.IsDefaultPort || location.UserInfo.Length != 0 ||
                    location.Host is not ("release-assets.githubusercontent.com" or "objects.githubusercontent.com"))
                    throw new HttpRequestException("The update download returned an unexpected response.");
                url = location;
            }
        }
        throw new HttpRequestException("Too many update download redirects.");
    }

    private static async Task CopyAndVerify(Stream input, Stream output, long expected, IncrementalHash? hash,
        IProgress<int>? progress, CancellationToken token)
    {
        byte[] buffer = new byte[81920];
        long total = 0;
        int previousPercentage = -1;
        int count;
        while ((count = await input.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
        {
            total += count;
            if (total > expected)
                throw new InvalidDataException("Update file is larger than declared.");
            hash?.AppendData(buffer, 0, count);
            await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            int percentage = (int)(total * 100 / expected);
            if (percentage != previousPercentage)
                progress?.Report(previousPercentage = percentage);
        }
        if (total != expected)
            throw new InvalidDataException("Update file is incomplete.");
    }

    internal static async Task ExtractExecutable(string packagePath, string outputPath, Version version, CancellationToken token)
    {
        using var zip = ZipFile.OpenRead(packagePath);
        var matches = zip.Entries.Where(entry => entry.FullName.Equals("3MFTranslator.exe", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches is not [ZipArchiveEntry executable] || executable.Length is <= 0 or > MaxPackageSize)
            throw new InvalidDataException("The portable executable is missing from the update package.");
        using (Stream input = executable.Open())
        await using (var output = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            await CopyAndVerify(input, output, executable.Length, null, null, token).ConfigureAwait(false);
        if (!Version.TryParse(System.Diagnostics.FileVersionInfo.GetVersionInfo(outputPath).FileVersion, out Version? actual) ||
            DisplayVersion(actual) != version)
            throw new InvalidDataException("The executable version does not match the release.");
    }

    internal static Version ReadReleaseVersion(JsonElement release)
    {
        if (release.ValueKind != JsonValueKind.Object ||
            !release.TryGetProperty("tag_name", out JsonElement name) ||
            name.ValueKind != JsonValueKind.String || name.GetString() is not string tag ||
            !Version.TryParse(tag.StartsWith('v') ? tag[1..] : tag, out Version? version))
            throw new InvalidDataException("GitHub returned an invalid release version.");

        return DisplayVersion(version);
    }

    private static Version DisplayVersion(Version version) => version.Revision > 0
        ? version
        : new Version(version.Major, version.Minor, Math.Max(version.Build, 0));
}
