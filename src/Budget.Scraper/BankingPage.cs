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
    /// access code while it was in fact restoring the session on its way to /dashboard.
    /// </summary>
    public async Task<LoginState> WaitForLoginStateAsync(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (IsLoggedIn)
            {
                return LoginState.LoggedIn;
            }

            if (await IsVisibleAsync(CodeInput()) || await IsVisibleAsync(AccessCodeMethodButton()))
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

        // Once the banking session itself has expired, Rabobank first offers the login methods
        // (Rabo App, scanner, Random Reader, access code). The device is still known, so the
        // access code is all we need — pick that method before typing it.
        if (!await IsVisibleAsync(CodeInput()) && await IsVisibleAsync(AccessCodeMethodButton()))
        {
            Log.Information("Choosing the access-code login method on {Url}.", Url);
            await AccessCodeMethodButton().ClickAsync(new LocatorClickOptions { Timeout = 15 * 1000 });
        }

        await CodeInput().FillAsync(code, new LocatorFillOptions { Timeout = 30 * 1000 });
        await CodeInput().PressAsync("Enter", new LocatorPressOptions { Timeout = 30 * 1000 });
    }

    private async Task<bool> IsVisibleAsync(ILocator locator)
    {
        try
        {
            return await locator.IsVisibleAsync();
        }
        catch (PlaywrightException)
        {
            // The document was replaced while we looked at it; the caller will look again.
            return false;
        }
    }

    public ILocator AccountName() => _page.Locator("#account-name");

    // The access-code field lives inside a shadow root, where the CSS engine does not reach it
    // from the page; the accessibility tree does.
    public ILocator CodeInput() => _page.GetByRole(AriaRole.Textbox).First;

    public ILocator AccessCodeMethodButton() => _page.GetByRole(AriaRole.Button, new PageGetByRoleOptions
    {
        NameRegex = new Regex("toegangscode|access code", RegexOptions.IgnoreCase)
    });

    public ILocator PaymentAccountRowItem() => _page.Locator("feature-product-overview-card-item:first-child").GetByText("Gezamenlijk betaal");
    public ILocator DownloadTransactionsLink() => _page.GetByText("Download transacties");
    public ILocator FromLastDownloadRadioButton() => _page.Locator("[data-test=\"period-radio-last_download\"]").GetByText("Vanaf de laatste download");
    public ILocator DownloadTransactionsSubmit() => _page.Locator("[data-test=\"download-button\"]");
}
