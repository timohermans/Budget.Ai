using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace Budget.Scraper;

public enum LoginState
{
    Unknown,
    LoggedIn,
    AccessCodeRequired
}

public class BankingPage
{
    // Only /dashboard means logged in. /welcome is the QR screen and /start is the access-code
    // screen, but both are also just hops on the way in: with a live session the app walks
    // /welcome -> /start -> /online/nl -> /dashboard itself, without any code.
    public static readonly Regex DashboardUrl = new(@".*/dashboard$");

    private readonly IPage _page;

    public BankingPage(IPage page)
    {
        _page = page;
    }

    public bool IsLoggedIn => DashboardUrl.IsMatch(_page.Url);

    public string Url => _page.Url;

    public async Task GotoAsync()
    {
        await _page.GotoAsync("https://bankieren.rabobank.nl/welcome");
    }

    /// <summary>
    /// Waits for the login flow to settle into an outcome instead of judging the first URL that
    /// happens to be on screen. /start is transient, so a cold start looked like it needed an
    /// access code while it was in fact restoring the session on its way to /dashboard. The
    /// grace period keeps us from touching the form during that restore, and the timeout bounds
    /// how long a screen without a usable login method can stall a run.
    /// </summary>
    public async Task<LoginState> WaitForLoginStateAsync(TimeSpan grace, TimeSpan timeout)
    {
        var started = DateTime.UtcNow;
        var deadline = started + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (IsLoggedIn)
            {
                return LoginState.LoggedIn;
            }

            if (DateTime.UtcNow - started >= grace
                && (await IsVisibleAsync(CodeInput()) || await IsVisibleAsync(AccessCodeMethodButton())))
            {
                return LoginState.AccessCodeRequired;
            }

            await Task.Delay(250);
        }

        return LoginState.Unknown;
    }

    public async Task<bool> WaitForDashboardAsync(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (IsLoggedIn)
            {
                return true;
            }

            await Task.Delay(250);
        }

        return IsLoggedIn;
    }

    public async Task LoginAsync()
    {
        var code = Environment.GetEnvironmentVariable("BANKING_LOGIN_CODE");
        if (string.IsNullOrWhiteSpace(code))
        {
            throw new InvalidOperationException("BANKING_LOGIN_CODE is not set, so the access code cannot be entered.");
        }

        // TODO: I'm really wondering if this is necessary. Remove in future and test again.

        // The page can reload while the code is being typed — Rabobank's prelogin redirect and
        // the login-method switch both do that — so an interrupted attempt is retried rather
        // than treated as a failed login. Playwright reports action timeouts as
        // System.TimeoutException, which is why both types are caught here. The dashboard URL
        // decides whether the run succeeded; this method never does.
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            if (IsLoggedIn)
            {
                return;
            }

            try
            {
                // Once the banking session itself has expired, Rabobank first offers the login
                // methods (Rabo App, scanner, Random Reader, access code). The device is still
                // known, so the access code is all we need — pick that method before typing it.
                if (!await IsVisibleAsync(CodeInput()) && await IsVisibleAsync(AccessCodeMethodButton()))
                {
                    Log.Information("Choosing the access-code login method on {Url}.", Url);
                    await AccessCodeMethodButton().ClickAsync(new LocatorClickOptions { Timeout = 15 * 1000 });
                }

                await CodeInput().FillAsync(code, new LocatorFillOptions { Timeout = 15 * 1000 });

                // The field submits itself once the last digit is in, which detaches it and
                // sends the page to the dashboard. Enter is only the fallback for when it does
                // not, so do not wait on it while the login is already completing.
                if (await WaitForDashboardAsync(TimeSpan.FromSeconds(3)))
                {
                    return;
                }

                await CodeInput().PressAsync("Enter", new LocatorPressOptions { Timeout = 10 * 1000 });
                return;
            }
            catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
            {
                Log.Debug(ex, "Access code attempt {Attempt} was interrupted; checking the page again", attempt);

                // A navigation takes a moment to commit. If the session turned out to be alive
                // and the app is now walking to the dashboard, let it finish and stop typing.
                if (await WaitForDashboardAsync(TimeSpan.FromSeconds(5)))
                {
                    return;
                }
            }
        }
    }

    private async Task<bool> IsVisibleAsync(ILocator locator)
    {
        try
        {
            return await locator.IsVisibleAsync();
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
        {
            // The document was replaced while we looked at it; the caller will look again.
            return false;
        }
    }

    // The access-code field lives inside a shadow root, where the CSS engine does not reach it
    // from the page; the accessibility tree does.
    public ILocator CodeInput() => _page.GetByRole(AriaRole.Textbox).First;

    public ILocator AccessCodeMethodButton() => _page.GetByRole(AriaRole.Button, new PageGetByRoleOptions
    {
        NameRegex = new Regex("toegangscode|access code", RegexOptions.IgnoreCase)
    });

    // The overview lists each payment account as a link whose accessible name starts with the
    // account name, e.g. "Gezamenlijk betaal. Saldo € 2.863,48. Rekeninghouder ...". Rabobank
    // replaced the old #account-name heading with these cards in December 2026, so the account
    // is picked from the overview instead of asserted by id.
    public ILocator PaymentAccountLink(string accountName) => _page.GetByRole(AriaRole.Link,
        new PageGetByRoleOptions { NameRegex = new Regex($"^{Regex.Escape(accountName)}\\b") });

    public ILocator DownloadTransactionsLink() => _page.GetByText("Download transacties");
    public ILocator FromLastDownloadRadioButton() => _page.Locator("[data-test=\"period-radio-last_download\"]").GetByText("Vanaf de laatste download");
    public ILocator DownloadTransactionsSubmit() => _page.Locator("[data-test=\"download-button\"]");
}
