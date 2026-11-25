using Microsoft.Playwright;

namespace Budget.Scraper;

public class BankingPage
{
    private readonly IPage _page;

    public BankingPage(IPage page)
    {
        _page = page;
    }

    public async Task GotoAsync()
    {
        await _page.GotoAsync("https://bankieren.rabobank.nl/welcome");
    }

    public async Task LoginAsync()
    {
        var code = Environment.GetEnvironmentVariable("BANKING_LOGIN_CODE");
        if (string.IsNullOrWhiteSpace(code))
        {
            throw new InvalidOperationException("BANKING_LOGIN_CODE is not set, so the access code cannot be entered.");
        }

        await CodeInput().FillAsync(code, new LocatorFillOptions { Timeout = 10 * 1000 });
        await CodeInput().PressAsync("Enter");
    }

    public ILocator AccountName() => _page.Locator("#account-name");

    // The access-code field lives inside a shadow root, where the CSS engine does not reach it
    // from the page; the accessibility tree does.
    public ILocator CodeInput() => _page.GetByRole(AriaRole.Textbox);
    public ILocator PaymentAccountRowItem() => _page.Locator("feature-product-overview-card-item:first-child").GetByText("Gezamenlijk betaal");
    public ILocator DownloadTransactionsLink() => _page.GetByText("Download transacties");
    public ILocator FromLastDownloadRadioButton() => _page.Locator("[data-test=\"period-radio-last_download\"]").GetByText("Vanaf de laatste download");
    public ILocator DownloadTransactionsSubmit() => _page.Locator("[data-test=\"download-button\"]");
}