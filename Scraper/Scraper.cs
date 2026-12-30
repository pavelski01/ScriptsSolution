#:package Microsoft.Playwright@1.*
#:property PublishAot=false 

using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

if (args.Length < 4)
{
    Console.WriteLine("Usage: scraper <course_domains> <url_template> <course_id> <start_id> [<end_id>]");
    return;
}

var options = ScraperOptions.Parse(args);

if (Microsoft.Playwright.Program.Main(["install", "firefox"]) != 0)
{
    return;
}

using var playwright = await Playwright.CreateAsync();
await using var browserContext = await OpenFirefoxBrowserAsync(playwright);
var page = browserContext.Pages[0] ?? await browserContext.NewPageAsync();

await ImportFirefoxCookiesAsync(browserContext, options.CourseDomains);

await page.GotoAsync(options.LectureUrl(options.LectureStartId));
Console.Write("Log in, then press Enter...");
Console.ReadLine();

await ScrapAsync(browserContext, page, options);

static async Task ScrapAsync(IBrowserContext context, IPage page, ScraperOptions options)
{
    var misses = 0;
    for (var lectureId = options.LectureStartId; options.LectureEndId is { } end ? lectureId <= end : misses < options.MaximumMisses; lectureId++)
    {
        if (lectureId != options.LectureStartId)
        {
            var seconds = Random.Shared.Next((int)options.MinimumDelay.TotalSeconds, (int)options.MaximumDelay.TotalSeconds + 1);

            Console.WriteLine($"waiting {seconds}s...");
            await Task.Delay(TimeSpan.FromSeconds(seconds));
        }

        try
        {
            var found = await ProcessLectureAsync(context, page, lectureId, options);
            misses = found ? 0 : misses + 1;
        }
        catch (OperationCanceledException ex)
        {
            Console.WriteLine($"{lectureId}: {ex.Message}, stopping");
            break;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"{lectureId}: failed: {ex.Message}");
            misses++;
        }
    }
}

static async Task ImportFirefoxCookiesAsync(IBrowserContext browserContext, string[] courseDomains)
{
    const string IsHttpOnlyPrefix = "#HttpOnly_";    
    var cookieFile = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.txt");
    try
    {
        await RunProcessAsync("yt-dlp", ["--cookies-from-browser", "firefox", "--cookies", cookieFile, "--skip-download", "https://example.com"]);

        var cookies = new List<Cookie>();
        foreach (var rawLine in File.ReadLines(cookieFile))
        {
            var isHttpOnly = rawLine.StartsWith(IsHttpOnlyPrefix);
            var line = isHttpOnly ? rawLine[IsHttpOnlyPrefix.Length..] : rawLine;

            if (line.StartsWith('#') || line.Split('\t') is not [var domain, _, var path, var secure, var expires, var name, var value])
            {
                continue;
            }

            var host = domain.TrimStart('.');
            if (!courseDomains.Any(domain => host == domain || host.EndsWith($".{domain}")))
            {
                continue;
            }

            cookies.Add(new Cookie
            {
                Domain = domain,
                Path = path,
                Secure = secure == "TRUE",
                HttpOnly = isHttpOnly,
                Expires = long.TryParse(expires, out var expire) && expire > 0 ? expire : -1,
                Name = name,
                Value = value
            });
        }

        await browserContext.AddCookiesAsync(cookies);
    }
    finally
    {
        File.Delete(cookieFile);
    }
}

static async Task<bool> ProcessLectureAsync(IBrowserContext browserContext, IPage page, long id, ScraperOptions options)
{
    var playlistCompletionSource = new TaskCompletionSource<IRequest>();

    void Capture(object? _, IRequest request)
    {
        if (Patterns.MasterPlaylist().IsMatch(request.Url))
        {
            playlistCompletionSource.TrySetResult(request);
        }
    }

    browserContext.Request += Capture;
    try
    {
        var response = await page.GotoAsync(options.LectureUrl(id));
        if (await page.GetByText(Patterns.PageNotFound()).CountAsync() > 0)
        {
            throw new OperationCanceledException("Page not found");
        }
        var isSuccess = response is { Ok: true } && page.Url.Contains($"/lectures/{id}");
        if (!isSuccess)
        {
            Console.WriteLine($"{id}: skipped");
            return false;
        }

        var title = Sanitize($"{id} - {await page.TitleAsync()}");
        Console.WriteLine(title);
        var directory = Directory.CreateDirectory(Path.Combine(options.OutputDirectory, title)).FullName;

        await SaveVideoAsync(browserContext, playlistCompletionSource.Task, directory, options);
        await SaveTextAsync(page, directory);
        await SaveAttachmentsAsync(browserContext, page, directory);
        return true;
    }
    finally
    {
        browserContext.Request -= Capture;
    }
}

static Task<IBrowserContext> OpenFirefoxBrowserAsync(IPlaywright playwright) =>
    playwright.Firefox.LaunchPersistentContextAsync(
        Path.GetFullPath(".profile-firefox"),
        new BrowserTypeLaunchPersistentContextOptions
        { 
            Headless = false 
        });

static Task<IBrowserContext> OpenChromiumBrowserAsync(IPlaywright playwright) =>
    playwright.Chromium.LaunchPersistentContextAsync(
        Path.GetFullPath(".profile"),
        new BrowserTypeLaunchPersistentContextOptions
        {
            Channel = "chrome",
            Headless = false
        });

static async Task SaveVideoAsync(IBrowserContext browserContext, Task<IRequest> playlistOperation, string directory, ScraperOptions options)
{
    IRequest playlist;
    try
    {
        playlist = await playlistOperation.WaitAsync(options.PlayerTimeout);
    }
    catch (TimeoutException)
    {
        Console.WriteLine("  no video playlist found");
        return;
    }

    await DownloadVideoAsync(browserContext, playlist, directory);
}

static async Task SaveTextAsync(IPage page, string directory)
{
    var content = page.Locator(".lecture-content");
    if (await content.CountAsync() == 0)
    {
        return;
    }

    await File.WriteAllTextAsync(Path.Combine(directory, "lecture.txt"), await content.First.InnerTextAsync());
}

static async Task SaveAttachmentsAsync(IBrowserContext browserContext, IPage page, string directory)
{
    foreach (var link in await page.Locator(".lecture-attachment a.download").AllAsync())
    {
        var href = await link.GetAttributeAsync("href");
        if (href is null) continue;

        var url = new Uri(new Uri(page.Url), href).ToString();
        var response = await browserContext.APIRequest.GetAsync(url);

        if (!response.Ok)
        {
            Console.WriteLine($"  attachment failed: {response.Status}");
            continue;
        }

        var name = Sanitize(await link.InnerTextAsync());
        await File.WriteAllBytesAsync(Path.Combine(directory, name), await response.BodyAsync());
    }
}

static async Task DownloadVideoAsync(IBrowserContext browserContext, IRequest request, string directory)
{
    var headers = await request.AllHeadersAsync();
    var cookieFile = Path.GetTempFileName();
    try
    {
        await ExportCookiesAsync(browserContext, cookieFile);
        string[] common =
        [
            "--no-part",
            "--restrict-filenames",
            "--concurrent-fragments", "1",
            "--retries", "10",
            "--fragment-retries", "10",
            "--retry-sleep", "http:exp=2:60",
            "--retry-sleep", "fragment:exp=2:60",
            "--abort-on-unavailable-fragments",
            "--user-agent", headers["user-agent"],
            "--referer", "https://player.hotmart.com/",
            "--cookies", cookieFile,
            "--paths", directory,
            "--output", "video.%(ext)s"
        ];

        await RunProcessAsync("yt-dlp", [.. common, "--downloader", "ffmpeg", request.Url]);
        await RunProcessAsync("yt-dlp", [.. common, "--skip-download", "--write-subs", "--sub-langs", "pl.*,en.*", request.Url]);
    }
    finally
    {
        File.Delete(cookieFile);
    }
}

static async Task ExportCookiesAsync(IBrowserContext browserContext, string path)
{
    var cookies = await browserContext.CookiesAsync();
    var lines = cookies.Select(cookie => string.Join('\t',
        cookie.Domain,
        cookie.Domain.StartsWith('.') ? "TRUE" : "FALSE",
        cookie.Path,
        cookie.Secure ? "TRUE" : "FALSE",
        cookie.Expires < 0 ? 0 : (long)cookie.Expires,
        cookie.Name,
        cookie.Value));

    await File.WriteAllLinesAsync(path, lines.Prepend("# Netscape HTTP Cookie File"));
}

static async Task RunProcessAsync(string fileName, IEnumerable<string> arguments)
{
    using var process = Process.Start(new ProcessStartInfo(fileName, arguments))!;
    await process.WaitForExitAsync();

    if (process.ExitCode != 0)
    {
        Console.WriteLine($"  {fileName} exit code {process.ExitCode}");
    }
}

static string Sanitize(string value)
{
    var invalid = Path.GetInvalidFileNameChars().Append('%').ToHashSet();
    var clean = new string([.. value.Select(character => invalid.Contains(character) ? '_' : character)]).Trim();
    return clean.Length > 80 ? clean[..80].Trim() : clean;
}

sealed record ScraperOptions(string[] CourseDomains, string UrlTemplate, long CourseId, long LectureStartId, long? LectureEndId)
{
    public int MaximumMisses { get; } = 5;
    public TimeSpan MinimumDelay { get; } = TimeSpan.FromSeconds(30);
    public TimeSpan MaximumDelay { get; } = TimeSpan.FromMinutes(2);
    public TimeSpan PlayerTimeout { get; } = TimeSpan.FromSeconds(30);
    public string OutputDirectory { get; } = "course";

    public string LectureUrl(long lectureId) => UrlTemplate.Replace("{CourseId}", CourseId.ToString()).Replace("{LectureId}", lectureId.ToString());

    public static ScraperOptions Parse(string[] args) => new(
        CourseDomains: args[0].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries),
        UrlTemplate: args[1],
        CourseId: long.Parse(args[2]),
        LectureStartId: long.Parse(args[3]),
        LectureEndId: args.Length < 5 ? null : long.Parse(args[4])
    );
}

static partial class Patterns
{
    [GeneratedRegex(@"/master-pkg-t[^/?]*\.m3u8(\?|$)")]
    public static partial Regex MasterPlaylist();

    [GeneratedRegex("Sorry, we couldn.t find that page")]
    public static partial Regex PageNotFound();
}
