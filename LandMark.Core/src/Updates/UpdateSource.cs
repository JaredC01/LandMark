using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LandMark.Updates;

/// <summary>The newest release: its version (such as 0.8.0) and its downloads' sizes by name.</summary>
public sealed record ReleaseInfo(string Version, IReadOnlyDictionary<string, long> Files);

/// <summary>Where updates come from.</summary>
public interface IUpdateSource
{
    Task<ReleaseInfo> LatestAsync(CancellationToken ct);
    /// <summary>A release's signed list, or null when the release has none.</summary>
    Task<byte[]?> ManifestAsync(string version, CancellationToken ct);
    Task<Stream> OpenAsync(string version, string file, CancellationToken ct);
}

/// <summary>
/// LandMark's releases on GitHub. The only network use in LandMark: plain downloads over HTTPS that send nothing about
/// this computer, its settings or its characters. Addresses are built here, never taken from a reply.
/// </summary>
public sealed partial class GitHubReleases : IUpdateSource, IDisposable
{
    private const string Repository = "JaredC01/LandMark";
    private const int MaxReply = 4 * 1024 * 1024;
    private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(20);

    private readonly HttpClient _http;

    public GitHubReleases()
    {
        _http = new HttpClient(new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(15),
            MaxAutomaticRedirections = 5,
            UseCookies = false,
        }) { Timeout = Timeout.InfiniteTimeSpan };
        // GitHub refuses requests that don't name the app.
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("LandMark");
    }

    public static string PageOf(string version) => $"https://github.com/{Repository}/releases/tag/v{version}";

    private static string FileOf(string version, string file) => $"https://github.com/{Repository}/releases/download/v{version}/{file}";

    public async Task<ReleaseInfo> LatestAsync(CancellationToken ct)
    {
        var reply = await GetAsync($"https://api.github.com/repos/{Repository}/releases/latest", MaxReply, ct).ConfigureAwait(false)
            ?? throw new HttpRequestException("GitHub has no release to offer.");
        return Parse(reply);
    }

    public Task<byte[]?> ManifestAsync(string version, CancellationToken ct) =>
        GetAsync(FileOf(version, UpdateManifest.FileName(version)), UpdateManifest.MaxBytes, ct);

    public async Task<Stream> OpenAsync(string version, string file, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(ReplyTimeout);
        var response = await _http.GetAsync(FileOf(version, file), HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
        try
        {
            response.EnsureSuccessStatusCode();
            // Disposing the stream closes the response with it.
            return await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    /// <summary>Reads GitHub's description of a release. Throws when it isn't one this version understands.</summary>
    public static ReleaseInfo Parse(byte[] reply)
    {
        using var json = JsonDocument.Parse(reply);
        var tag = json.RootElement.GetProperty("tag_name").GetString() ?? "";
        if (!TagPattern().IsMatch(tag)) throw new FormatException("The newest release's tag isn't a version.");
        var files = new Dictionary<string, long>();
        foreach (var asset in json.RootElement.GetProperty("assets").EnumerateArray())
            if (asset.GetProperty("name").GetString() is { } name) files[name] = asset.GetProperty("size").GetInt64();
        return new ReleaseInfo(tag[1..], files);
    }

    [GeneratedRegex(@"\Av\d{1,5}\.\d{1,5}\.\d{1,5}\z")]
    private static partial Regex TagPattern();

    /// <summary>A small reply in full, or null when there's nothing at that address.</summary>
    private async Task<byte[]?> GetAsync(string url, int max, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(ReplyTimeout);
        using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        await using var body = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
        using var copy = new MemoryStream();
        var buffer = new byte[16 * 1024];
        for (int n; (n = await body.ReadAsync(buffer, limit.Token).ConfigureAwait(false)) > 0;)
        {
            if (copy.Length + n > max) throw new InvalidDataException("GitHub's reply is too long.");
            copy.Write(buffer, 0, n);
        }
        return copy.ToArray();
    }

    public void Dispose() => _http.Dispose();
}
