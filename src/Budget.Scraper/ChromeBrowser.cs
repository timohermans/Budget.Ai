using System.Diagnostics;
using Microsoft.Playwright;

namespace Budget.Scraper;

public class ChromeBrowser : IAsyncDisposable
{
    private readonly string _browserPath;
    private readonly string _cdpPort;
    private IPlaywright? _playwright;
    private Process? _process = null;
    private IBrowser? _browser;

    public ChromeBrowser(string browserPath, string cdpPort)
    {
        _browserPath = browserPath;
        _cdpPort = cdpPort;
    }

    public string CdpUrl => $"http://127.0.0.1:{_cdpPort}";

    private static string UserDataDir =>
        Environment.GetEnvironmentVariable("BANKING_CHROME_PROFILE")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".budget-scraper-chrome");

    private static string DefaultChromeUserDataDir =>
        Environment.GetEnvironmentVariable("BANKING_CHROME_SOURCE")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Library", "Application Support", "Google", "Chrome");

    // Cookies are what carry the logged-in session and are required. Everything else is
    // best effort: Chrome recreates it, and on macOS the cookie key lives in the Keychain,
    // not in Local State.
    private static readonly string[] SessionFiles =
    [
        "Local State",
        Path.Combine("Default", "Preferences")
    ];

    // Chrome moved this database in v96; older profiles still keep it at Default/Cookies.
    private static readonly string[] CookieFiles =
    [
        Path.Combine("Default", "Network", "Cookies"),
        Path.Combine("Default", "Cookies")
    ];

    private static void EnsureUserDataDir()
    {
        if (Directory.Exists(UserDataDir))
        {
            return;
        }

        // Copy into a staging directory and move it into place afterwards, so a failed copy
        // (locked file, denied path, disk full) can never leave a half profile that later
        // runs would happily treat as complete.
        var staging = $"{UserDataDir}.copying";
        if (Directory.Exists(staging))
        {
            Directory.Delete(staging, recursive: true);
        }

        Log.Information("Copying the Chrome session to {Target} (one-time)...", UserDataDir);
        try
        {
            foreach (var relativePath in SessionFiles)
            {
                CopySessionFile(relativePath, staging, required: false);
            }

            var cookies = CookieFiles
                .FirstOrDefault(relativePath => File.Exists(Path.Combine(DefaultChromeUserDataDir, relativePath)));
            if (cookies is null)
            {
                throw new FileNotFoundException(
                    $"Could not read {string.Join(" or ", CookieFiles)} under {DefaultChromeUserDataDir}. " +
                    "Does this process have permission to read the Chrome profile?");
            }

            CopySessionFile(cookies, staging, required: true);

            Directory.Move(staging, UserDataDir);
            Log.Information("Chrome session copied.");
        }
        catch (Exception ex)
        {
            if (Directory.Exists(staging))
            {
                Directory.Delete(staging, recursive: true);
            }

            Log.Error(ex, $"Could not copy the Chrome session from {DefaultChromeUserDataDir}.");
            throw;
        }
    }

    private static void CopySessionFile(string relativePath, string staging, bool required)
    {
        var source = Path.Combine(DefaultChromeUserDataDir, relativePath);
        if (!File.Exists(source))
        {
            if (required)
            {
                throw new FileNotFoundException($"Could not read {source}.", source);
            }

            Log.Debug("Skipping {RelativePath}: not present", relativePath);
            return;
        }

        try
        {
            var destination = Path.Combine(staging, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(source, destination);
            Log.Debug("Copied {RelativePath}", relativePath);
        }
        catch (Exception ex) when (!required)
        {
            // Best effort: a locked or denied settings file costs a preference, not the session.
            // Reported at error level so it shows up in the OTLP log rather than only in the file.
            Log.Error(ex, "Could not copy {RelativePath}; continuing without it", relativePath);
        }
    }

    public bool LaunchedChrome { get; private set; }

    public async Task<IBrowser?> LaunchOrConnectAsync()
    {
        _playwright ??= await Playwright.CreateAsync();

        if (await IsCdpUpAsync())
        {
            Log.Debug("CDP is already running");
            _browser = await _playwright.Chromium.ConnectOverCDPAsync(CdpUrl);
            return _browser;
        }

        StartChrome();

        var up = false;
        for (var i = 0; i < 60 && !up; i++)
        {
            await Task.Delay(500);
            up = await IsCdpUpAsync();
        }

        if (!up)
        {
            Log.Fatal($"Could not reach {CdpUrl}, even after launching Chrome with the debugging port.");
            return null;
        }

        _browser = await _playwright.Chromium.ConnectOverCDPAsync(CdpUrl);
        return _browser;
    }

    /// <summary>
    /// Closes the scraper's own Chrome instance, and only that one. The user's browser is
    /// never touched: it runs from a different profile, so it has nothing to do with us.
    /// </summary>
    public async Task QuitAsync()
    {
        var pids = ScraperChromeProcessIds();
        if (pids.Length == 0)
        {
            return;
        }

        Log.Information("Closing the scraper Chrome ({Count} process(es))...", pids.Length);
        Signal(pids, "-TERM");
        if (await WaitUntilClosedAsync(20))
        {
            return;
        }

        Log.Information("Scraper Chrome did not close in time; killing it.");
        Signal(ScraperChromeProcessIds(), "-KILL");
        await WaitUntilClosedAsync(10);
    }

    public async ValueTask DisposeAsync()
    {
        _process?.Dispose();

        // Ask Chrome to shut itself down through Browser.close so it takes its normal exit
        // path, which is what flushes the cookie database. A signal does not, and the session
        // is only as durable as what actually reaches disk.
        if (_browser is not null)
        {
            try
            {
                await _browser.CloseAsync();
            }
            catch (PlaywrightException ex)
            {
                Log.Debug(ex, "Could not close the browser over CDP");
            }

            _browser = null;
        }

        if (_playwright is not null)
        {
            if (_playwright is IAsyncDisposable asyncDisposable)
            {
                await asyncDisposable.DisposeAsync();
            }
            else if (_playwright is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }

        await QuitAsync();
    }

    private async Task<bool> WaitUntilClosedAsync(int attempts)
    {
        for (var i = 0; i < attempts; i++)
        {
            await Task.Delay(500);
            if (ScraperChromeProcessIds().Length == 0)
            {
                return true;
            }
        }

        return false;
    }

    private static string[] ScraperChromeProcessIds()
    {
        var info = new ProcessStartInfo("/usr/bin/pgrep")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true
        };
        info.ArgumentList.Add("-f");
        info.ArgumentList.Add("--");
        info.ArgumentList.Add($"--user-data-dir={UserDataDir}");

        using var process = Process.Start(info);
        if (process is null)
        {
            return [];
        }

        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();

        return output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static void Signal(string[] pids, string signal)
    {
        if (pids.Length == 0)
        {
            return;
        }

        var info = new ProcessStartInfo("/bin/kill") { UseShellExecute = false };
        info.ArgumentList.Add(signal);
        foreach (var pid in pids)
        {
            info.ArgumentList.Add(pid);
        }

        using var process = Process.Start(info);
        process?.WaitForExit();
    }

    private void StartChrome()
    {
        LaunchedChrome = true;
        EnsureUserDataDir();

        var info = new ProcessStartInfo(_browserPath) { UseShellExecute = false };
        info.ArgumentList.Add($"--remote-debugging-port={_cdpPort}");
        info.ArgumentList.Add($"--user-data-dir={UserDataDir}");
        // Rabobank's authenticated session is a session-scoped cookie, and Chrome only writes
        // those to disk when it intends to restore the previous session. Without this the
        // login is lost on the next restart, which is why runs started failing hours apart.
        info.ArgumentList.Add("--restore-last-session");
        info.ArgumentList.Add("--hide-crash-restore-bubble");
        // macOS marks windows as occluded while the screen is locked, and Chrome then throttles
        // or freezes the renderer. Rabobank's login page builds its form in JavaScript, so on an
        // idle machine the spinner never gave way to the access-code field within the timeout.
        info.ArgumentList.Add("--disable-backgrounding-occluded-windows");
        info.ArgumentList.Add("--disable-renderer-backgrounding");
        info.ArgumentList.Add("--disable-background-timer-throttling");

        var process = Process.Start(info);
        _process = process;
    }

    private async Task<bool> IsCdpUpAsync()
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromMilliseconds(500) };
        try
        {
            using var response = await client.GetAsync($"{CdpUrl}/json/version");
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }
}
