using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using LinkedInAutoApply.Models;
using LinkedInAutoApply.Services;

namespace LinkedInAutoApply.Automation;

public sealed class LinkedInApplyBot
{
    private readonly AppConfig _config;
    private readonly ResumeProfile _profile;
    private readonly CsvLogger _logger;
    private readonly JobMatcher _matcher;

    public LinkedInApplyBot(AppConfig config, ResumeProfile profile, CsvLogger logger, JobMatcher matcher)
    {
        _config = config;
        _profile = profile;
        _logger = logger;
        _matcher = matcher;
    }

    private static string? ResolveBrowserExecutable(AppConfig config)
    {
        var fromEnv = Environment.GetEnvironmentVariable("CHROME_PATH");
        var candidates = new[] {
            config.BrowserExecutablePath,
            fromEnv,
            @"C:\Program Files\Google\Chrome\Application\chrome.exe",
            @"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe",
            @"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
            @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe"
        };
        foreach (var c in candidates) { if (!string.IsNullOrWhiteSpace(c) && File.Exists(c)) return c; }
        return null;
    }

    public async Task RunAsync(CancellationToken ct = default)
    {
        ValidateConfig();

        using var playwright = await Playwright.CreateAsync();
        var executablePath = ResolveBrowserExecutable(_config);
        var userDataDir = Path.GetFullPath(_config.UserDataDir);
        if (_config.UsePersistentBrowserProfile) Directory.CreateDirectory(userDataDir);

        IBrowserContext context;
        IBrowser? browser = null;
        if (_config.UsePersistentBrowserProfile)
        {
            Console.WriteLine($"Using persistent browser profile: {userDataDir}");
            var opts = new BrowserTypeLaunchPersistentContextOptions
            {
                Headless = _config.Headless,
                SlowMo = _config.SlowMoMs,
                ViewportSize = new ViewportSize { Width = 1360, Height = 900 },
                Locale = "en-IN",
                IgnoreDefaultArgs = new[] { "--enable-automation" },
                Args = new[] { "--disable-blink-features=AutomationControlled", "--start-maximized", "--no-first-run", "--no-default-browser-check" }
            };
            if (!string.IsNullOrWhiteSpace(executablePath))
            {
                opts.ExecutablePath = executablePath;
                Console.WriteLine("Using browser executable: " + executablePath);
            }
            else { opts.Channel = "chrome"; }
            try { context = await playwright.Chromium.LaunchPersistentContextAsync(userDataDir, opts); }
            catch (Exception ex)
            {
                Console.WriteLine("Persistent Chrome launch failed (" + ex.Message + "). Falling back to bundled browser.");
                var fallbackOpts = new BrowserTypeLaunchPersistentContextOptions { Headless = _config.Headless, SlowMo = _config.SlowMoMs, ViewportSize = new ViewportSize { Width = 1360, Height = 900 }, Locale = "en-IN", IgnoreDefaultArgs = new[] { "--enable-automation" }, Args = new[] { "--disable-blink-features=AutomationControlled", "--no-first-run", "--no-default-browser-check" } };
                context = await playwright.Chromium.LaunchPersistentContextAsync(userDataDir, fallbackOpts);
            }
        }
        else
        {
            var launch = new BrowserTypeLaunchOptions { Headless = _config.Headless, SlowMo = _config.SlowMoMs, Args = new[] { "--disable-blink-features=AutomationControlled" } };
            if (!string.IsNullOrWhiteSpace(executablePath)) launch.ExecutablePath = executablePath;
            try { if (string.IsNullOrWhiteSpace(executablePath)) launch.Channel = "chrome"; browser = await playwright.Chromium.LaunchAsync(launch); }
            catch { launch.Channel = null; launch.ExecutablePath = null; browser = await playwright.Chromium.LaunchAsync(launch); }
            var contextOptions = new BrowserNewContextOptions { ViewportSize = new ViewportSize { Width = 1360, Height = 900 }, Locale = "en-IN" };
            var storagePath = Path.GetFullPath(_config.StorageStatePath);
            if (File.Exists(storagePath)) { contextOptions.StorageStatePath = storagePath; Console.WriteLine($"Using saved LinkedIn session: {storagePath}"); }
            context = await browser.NewContextAsync(contextOptions);
        }

        context.SetDefaultTimeout(15000);
        var page = context.Pages.Count > 0 ? context.Pages[0] : await context.NewPageAsync();

        try
        {
            await EnsureLoggedInAsync(page, ct);

            var listings = await SearchListingsAsync(page, ct);
            Console.WriteLine($"Found {listings.Count} candidate listings (will review up to {_config.MaxListings}).");

            var seen = new HashSet<string>(_logger.GetAppliedOrSeenUrls(), StringComparer.OrdinalIgnoreCase);
            int reviewed = 0;

            foreach (var listing in listings)
            {
                if (reviewed >= _config.MaxListings) break;
                ct.ThrowIfCancellationRequested();

                var normalized = CsvLogger.NormalizeUrl(listing.Url);
                if (string.IsNullOrWhiteSpace(normalized)) continue;
                if (seen.Contains(normalized))
                {
                    Console.WriteLine($"[SKIP-DUP] Already logged: {listing.Title} | {listing.Company}");
                    continue;
                }

                reviewed++;
                Console.WriteLine();
                Console.WriteLine($"=== [{reviewed}/{_config.MaxListings}] {listing.Title} @ {listing.Company} ===");
                Console.WriteLine(listing.Url);

                await page.GotoAsync(listing.Url, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
                await page.WaitForTimeoutAsync(1200);

                listing.Description = await ExtractJobDescriptionAsync(page);
                var match = _matcher.Evaluate(_profile, listing.Description);
                listing.MatchPercent = match.Percent;
                listing.MatchedKeywords = match.Matched;
                listing.MissingKeywords = match.Missing;

                Console.WriteLine($"Match: {match.Percent}% ({match.Reason})");
                if (match.Matched.Count > 0) Console.WriteLine($"  Matched: {string.Join(", ", match.Matched.Take(12))}");
                if (match.Missing.Count > 0) Console.WriteLine($"  Missing: {string.Join(", ", match.Missing.Take(12))}");

                var dotNetInTitleOrJd = System.Text.RegularExpressions.Regex.IsMatch((listing.Title + " " + listing.Description), @"(\.net|dot\s*net|c#|asp\.net|vb\.net|blazor|maui|wpf|winforms|xamarin|entity\s*framework|ef\s*core)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (match.Percent < _config.MinMatchPercent && !dotNetInTitleOrJd)
                {
                    Console.WriteLine($"[SKIP] Below threshold {_config.MinMatchPercent}% and not a .NET role.");
                    _logger.Append(new ApplicationLogEntry
                    {
                        Company = listing.Company,
                        RoleTitle = listing.Title,
                        JobUrl = normalized,
                        Status = "Skipped",
                        Notes = $"Match {match.Percent}% < {_config.MinMatchPercent}% (non-.NET). Missing: {string.Join("|", match.Missing.Take(8))}"
                    });
                    seen.Add(normalized);
                    continue;
                }
                if (dotNetInTitleOrJd)
                {
                    Console.WriteLine("[RULE] .NET role detected - skipping match threshold and attempting apply.");
                }

                var applied = await TryApplyAsync(page, listing, normalized, ct);
                seen.Add(normalized);

                // Persist session after each attempt (non-persistent mode only).
                try {
                    if (!_config.UsePersistentBrowserProfile)
                    {
                        var storagePath = Path.GetFullPath(_config.StorageStatePath);
                        Directory.CreateDirectory(Path.GetDirectoryName(storagePath)!);
                        await context.StorageStateAsync(new BrowserContextStorageStateOptions { Path = storagePath });
                    }
                } catch { /* persistent profile already keeps session */ }

                if (!applied)
                {
                    Console.WriteLine("[INFO] Not submitted (paused/failed/unsupported). Logged.");
                }

                // Gentle pause between jobs.
                await page.WaitForTimeoutAsync(1200);
            }

            Console.WriteLine();
            Console.WriteLine("Done. Review the log: " + _logger.PathOnDisk);
        }
        finally
        {
            // Keep browser open briefly so user can see final state.
            if (!_config.Headless)
            {
                Console.WriteLine("Browser will remain open for 10 seconds (Ctrl+C to close earlier)...");
                try { await page.WaitForTimeoutAsync(10000); } catch { /* ignore */ }
            }
            try { await context.CloseAsync(); } catch { }
            try { if (browser != null) await browser.CloseAsync(); } catch { }
        }
    }

    private void ValidateConfig()
    {
        if (string.IsNullOrWhiteSpace(_config.TargetRole)) throw new InvalidOperationException("Config TargetRole is required.");
        if (string.IsNullOrWhiteSpace(_config.Location)) throw new InvalidOperationException("Config Location is required.");
        if (_config.MaxListings <= 0) _config.MaxListings = 20;
        if (_config.MinMatchPercent <= 0 || _config.MinMatchPercent > 100) _config.MinMatchPercent = 70;
        var resumePath = Path.GetFullPath(_config.ResumePath);
        if (!File.Exists(resumePath)) throw new FileNotFoundException($"Resume not found at '{resumePath}'. Set ResumePath in config.json.", resumePath);
    }

    private async Task EnsureLoggedInAsync(IPage page, CancellationToken ct)
    {
        Console.WriteLine("Opening LinkedIn...");
        await page.GotoAsync(_config.LinkedInBaseUrl, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        await page.WaitForTimeoutAsync(1500);

        var signedIn = await IsSignedInAsync(page);
        if (signedIn)
        {
            Console.WriteLine("LinkedIn session appears signed in.");
            return;
        }

        var email = FirstNonEmpty(
            Environment.GetEnvironmentVariable("LINKEDIN_GOOGLE_EMAIL"),
            Environment.GetEnvironmentVariable("GOOGLE_EMAIL"),
            _config.GoogleEmail);
        var password = FirstNonEmpty(
            Environment.GetEnvironmentVariable("LinkedIn_GOOGLE_PASSWORD"),
            Environment.GetEnvironmentVariable("GOOGLE_PASSWORD"),
            _config.GooglePassword);

        if (_config.AutoLoginWithGoogle)
        {
            if (string.IsNullOrWhiteSpace(email))
            {
                Console.Write("Google email: ");
                email = (Console.ReadLine() ?? "").Trim();
            }
            if (string.IsNullOrWhiteSpace(password))
            {
                Console.Write("Google password (input hidden): ");
                password = ReadPasswordMasked();
            }
        }

        if (_config.AutoLoginWithGoogle && !string.IsNullOrWhiteSpace(email) && !string.IsNullOrWhiteSpace(password))
        {
            Console.WriteLine("Attempting automatic Google sign-in...");
            var autoOk = await TryGoogleLoginAsync(page, email, password, ct);
            if (autoOk && await IsSignedInAsync(page))
            {
                Console.WriteLine("Google sign-in completed.");
                return;
            }

            Console.WriteLine("Automatic Google sign-in did not complete (common causes: 2FA/CAPTCHA/Google security prompt/passkey).");
            Console.WriteLine("Please finish sign-in manually in the browser, then press ENTER to continue.");
            Console.ReadLine();
            await page.WaitForTimeoutAsync(1000);
            return;
        }

        if (_config.AutoLoginWithGoogle)
        {
            Console.WriteLine("AutoLoginWithGoogle is enabled but credentials were not provided.");
        }

        Console.WriteLine();
        Console.WriteLine("ACTION REQUIRED: Please Sign in to LinkedIn in the opened browser window.");
        Console.WriteLine("After signing in (and completing any CAPTCHA/2FA), return here and press ENTER to continue.");
        Console.WriteLine("(The app will not type your password.)");
        Console.ReadLine();
        await page.WaitForTimeoutAsync(1000);

        if (!await IsSignedInAsync(page))
        {
            Console.WriteLine("Warning: still not detecting a signed-in session. Continuing anyway; apply flow may prompt login.");
        }
    }

    private async Task<bool> TryGoogleLoginAsync(IPage page, string email, string password, CancellationToken ct)
    {
        try
        {
            // Step 1: sign into Google account directly first (more reliable than OAuth-only flow).
            await EnsureGoogleAccountSignedInAsync(page, email, password, ct);

            // Step 2: open site login and click Continue with Google.
            var signInUrl = $"{_config.LinkedInBaseUrl.TrimEnd('/')}/profile/login_input.htm";
            await page.GotoAsync(signInUrl, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 60000 });
            await page.WaitForTimeoutAsync(1500);
            await DismissPopupsAsync(page);

            var googleButton = page.Locator(
                "button:has-text('Continue with Google'), button:has-text('Sign in with Google'), " +
                "a:has-text('Continue with Google'), a:has-text('Sign in with Google'), " +
                "button:has-text('Google'), [aria-label*='Google'], div[role='button']:has-text('Google')");
            if (await googleButton.CountAsync() == 0)
            {
                var signIn = page.GetByRole(AriaRole.Link, new() { NameRegex = new Regex("sign in|log in", RegexOptions.IgnoreCase) });
                if (await signIn.CountAsync() > 0) { try { await signIn.First.ClickAsync(new() { Timeout = 5000 }); } catch { } await page.WaitForTimeoutAsync(1500); }
                googleButton = page.Locator("button:has-text('Continue with Google'), button:has-text('Sign in with Google'), a:has-text('Continue with Google'), button:has-text('Google'), div[role='button']:has-text('Google')");
            }

            if (await googleButton.CountAsync() == 0)
            {
                Console.WriteLine("Could not find 'Continue with Google' button on LinkedIn. Please click it manually in the opened browser.");
                return await WaitForManualLoginAsync(page, ct, 180);
            }

            IPage authPage = page;
            var popupTask = page.Context.WaitForPageAsync(new() { Timeout = 7000 });
            try { await googleButton.First.ClickAsync(new() { Timeout = 10000 }); }
            catch { try { await googleButton.First.ClickAsync(new() { Force = true, Timeout = 10000 }); } catch (Exception ex) { Console.WriteLine("Could not click Google button: " + ex.Message); } }
            try { authPage = await popupTask; Console.WriteLine("Google sign-in opened in a popup window."); }
            catch { authPage = page; }
            await authPage.WaitForLoadStateAsync(LoadState.DOMContentLoaded);
            await authPage.WaitForTimeoutAsync(1500);

            // If Google account chooser appears, pick matching account or use another.
            await TrySelectGoogleAccountAsync(authPage, email);

            // Email/password only if Google asks for them.
            await FillGoogleEmailIfPresentAsync(authPage, email);
            await FillGooglePasswordIfPresentAsync(authPage, password);
            await ReportGoogleAuthIssuesAsync(authPage);
            try {
                var body = await authPage.InnerTextAsync("body");
                if (body.Contains("This browser or app may not be secure", StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine("[GOOGLE LOGIN] Google blocked automated browser sign-in ('not secure'). Do NOT keep retrying password.");
                    Console.WriteLine("[GOOGLE LOGIN] Please sign in manually in the opened browser window now (complete 2FA/CAPTCHA).");
                    Console.WriteLine("[GOOGLE LOGIN] Tip: if Google blocks this browser, sign in to Google in a normal Chrome window once, then rerun; this profile is shared for Indeed+LinkedIn.");
                    Console.WriteLine("[GOOGLE LOGIN] After you sign in successfully, the bot will detect it and continue.");
                    return await WaitForManualLoginAsync(page, ct, 300);
                }
            } catch { }

            Console.WriteLine("Waiting for Google/LinkedIn sign-in to complete (up to 180s). Complete 2FA/CAPTCHA/security prompts in the browser if asked...");
            for (int i = 0; i < 90; i++)
            {
                ct.ThrowIfCancellationRequested();
                await page.WaitForTimeoutAsync(2000);
                if (await IsSignedInAsync(page)) return true;
                if (authPage != page && authPage.IsClosed && await IsSignedInAsync(page)) return true;
                // Sometimes auth page remains but asks for account selection/password again.
                if (i % 5 == 0)
                {
                    try { await TrySelectGoogleAccountAsync(authPage, email); } catch { }
                    try { await FillGoogleEmailIfPresentAsync(authPage, email); } catch { }
                    try { await FillGooglePasswordIfPresentAsync(authPage, password); } catch { }
                }
                if (i % 10 == 0) await ReportGoogleAuthIssuesAsync(authPage);
            }

            return await IsSignedInAsync(page);
        }
        catch (Exception ex)
        {
            Console.WriteLine("Auto Google login error: " + ex.Message);
            return false;
        }
    }

    private async Task EnsureGoogleAccountSignedInAsync(IPage page, string email, string password, CancellationToken ct)
    {
        try
        {
            Console.WriteLine("Opening Google sign-in page...");
            await page.GotoAsync("https://accounts.google.com/ServiceLogin?hl=en&continue=https%3A%2F%2Fwww.google.com%2F", new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 60000 });
            await page.WaitForTimeoutAsync(1500);

            // Already signed in?
            var url = page.Url ?? "";
            if (url.Contains("myaccount.google.com", StringComparison.OrdinalIgnoreCase) || url.Contains("www.google.com", StringComparison.OrdinalIgnoreCase) && !url.Contains("accounts.google.com/signin", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine("Google account already signed in in this browser profile.");
                return;
            }

            var bodyText = "";
            try { bodyText = await page.InnerTextAsync("body"); } catch { }
            if (bodyText.Contains("Choose an account", StringComparison.OrdinalIgnoreCase))
            {
                await TrySelectGoogleAccountAsync(page, email);
                await page.WaitForTimeoutAsync(1500);
            }

            await FillGoogleEmailIfPresentAsync(page, email);
            await FillGooglePasswordIfPresentAsync(page, password);
            await ReportGoogleAuthIssuesAsync(page);
            try {
                var body = await page.InnerTextAsync("body");
                if (body.Contains("This browser or app may not be secure", StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine("[GOOGLE LOGIN] Google blocked automated browser sign-in ('not secure') during Google pre-login.");
                    Console.WriteLine("[GOOGLE LOGIN] Please sign in manually in the opened browser. The bot will wait and then continue.");
                    return;
                }
            } catch { }

            Console.WriteLine("If Google asks for 2FA/CAPTCHA/security verification, complete it in the opened browser (waiting up to 120s)...");
            for (int i = 0; i < 60; i++)
            {
                ct.ThrowIfCancellationRequested();
                await page.WaitForTimeoutAsync(2000);
                var u = page.Url ?? "";
                if (!u.Contains("accounts.google.com/signin", StringComparison.OrdinalIgnoreCase) && !u.Contains("accounts.google.com/v3/signin", StringComparison.OrdinalIgnoreCase))
                {
                    // likely signed in or redirected
                    try { var t = await page.InnerTextAsync("body"); if (!t.Contains("Wrong password", StringComparison.OrdinalIgnoreCase)) { Console.WriteLine("Google sign-in step completed (or redirected)."); return; } } catch { return; }
                }
                if (i % 5 == 0) { try { await FillGooglePasswordIfPresentAsync(page, password); } catch { } }
                if (i % 10 == 0) await ReportGoogleAuthIssuesAsync(page);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine("Google account pre-login warning: " + ex.Message);
        }
    }

    private static async Task TrySelectGoogleAccountAsync(IPage page, string email)
    {
        try
        {
            if (page.IsClosed) return;
            if (!string.IsNullOrWhiteSpace(email))
            {
                var acct = page.Locator($"div[data-identifier='{email}'], div:has-text('{email}')").First;
                if (await acct.CountAsync() > 0 && await acct.IsVisibleAsync()) { await acct.ClickAsync(new() { Timeout = 3000 }); await page.WaitForTimeoutAsync(1500); return; }
            }
            var useAnother = page.Locator("div:has-text('Use another account'), button:has-text('Use another account')").First;
            if (await useAnother.CountAsync() > 0 && await useAnother.IsVisibleAsync()) { await useAnother.ClickAsync(new() { Timeout = 3000 }); await page.WaitForTimeoutAsync(1000); }
        }
        catch { }
    }

    private static async Task FillGoogleEmailIfPresentAsync(IPage page, string email)
    {
        try
        {
            if (page.IsClosed || string.IsNullOrWhiteSpace(email)) return;
            var emailInput = page.Locator("input[type='email'], input[name='identifier'], #identifierId").First;
            if (await emailInput.CountAsync() > 0 && await emailInput.IsVisibleAsync())
            {
                var current = "";
                try { current = await emailInput.InputValueAsync(); } catch { }
                if (!string.Equals(current?.Trim(), email.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    await emailInput.FillAsync("");
                    await emailInput.PressSequentiallyAsync(email.Trim(), new() { Delay = 25 });
                }
                await ClickFirstVisibleAsync(page, "#identifierNext button, #identifierNext", "button:has-text('Next')", "button:has-text('Siguiente')");
                await page.WaitForTimeoutAsync(2000);
            }
        }
        catch { }
    }

    private static async Task FillGooglePasswordIfPresentAsync(IPage page, string password)
    {
        try
        {
            if (page.IsClosed || string.IsNullOrWhiteSpace(password)) return;
            var passInput = page.Locator("input[type='password']:visible, input[name='Passwd']:visible, input[aria-label*='password' i]:visible").First;
            if (await passInput.CountAsync() == 0)
            {
                // give it a moment
                for (int i=0;i<5;i++) { await page.WaitForTimeoutAsync(700); passInput = page.Locator("input[type='password']:visible, input[name='Passwd']:visible").First; if (await passInput.CountAsync() > 0) break; }
            }
            if (await passInput.CountAsync() > 0 && await passInput.IsVisibleAsync())
            {
                await passInput.FillAsync("");
                await passInput.PressSequentiallyAsync(password, new() { Delay = 25 });
                await ClickFirstVisibleAsync(page, "#passwordNext button, #passwordNext", "button:has-text('Next')", "button:has-text('Siguiente')");
                await page.WaitForTimeoutAsync(2500);
            }
        }
        catch { }
    }

    private async Task<bool> WaitForManualLoginAsync(IPage page, CancellationToken ct, int seconds)
    {
        Console.WriteLine($"Please sign in manually in the browser. Waiting up to {seconds}s...");
        for (int i = 0; i < seconds / 2; i++)
        {
            ct.ThrowIfCancellationRequested();
            await page.WaitForTimeoutAsync(2000);
            if (await IsSignedInAsync(page)) return true;
        }
        return await IsSignedInAsync(page);
    }

    private static async Task ReportGoogleAuthIssuesAsync(IPage authPage)
    {
        try
        {
            if (authPage.IsClosed) return;
            var text = "";
            try { text = await authPage.InnerTextAsync("body"); } catch { }
            if (string.IsNullOrWhiteSpace(text)) return;
            string[] signals = {
                "Wrong password", "Incorrect password", "couldn?t sign you in", "Couldn't sign you in",
                "This browser or app may not be secure", "Try using a different browser",
                "2-Step Verification", "2-step verification", "Verify it's you", "Verify it?s you",
                "Enter a code", "confirm it's you", "confirm it?s you", "passkey",
                "Too many failed attempts", "Couldn't find your Google Account"
            };
            foreach (var s in signals)
            {
                if (text.Contains(s, StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine("[GOOGLE LOGIN] Detected: " + s + " (manual action may be required in browser).");
                    return;
                }
            }
        }
        catch { }
    }
    private static async Task<bool> ClickFirstVisibleAsync(IPage page, params string[] selectors)
    {
        foreach (var sel in selectors)
        {
            try
            {
                var loc = page.Locator(sel).First;
                if (await loc.CountAsync() > 0 && await loc.IsVisibleAsync())
                {
                    await loc.ClickAsync(new() { Timeout = 5000 });
                    return true;
                }
            }
            catch { }
        }
        // fallback: JS click
        foreach (var sel in selectors)
        {
            try
            {
                var loc = page.Locator(sel).First;
                if (await loc.CountAsync() > 0)
                {
                    await loc.ClickAsync(new() { Force = true, Timeout = 3000 });
                    return true;
                }
            }
            catch { }
        }
        return false;
    }

    private static string FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim() ?? "";

    private static string ReadPasswordMasked()
    {
        var sb = new System.Text.StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) { Console.WriteLine(); break; }
            if (key.Key == ConsoleKey.Backspace)
            {
                if (sb.Length > 0) { sb.Length--; Console.Write("\b \b"); }
                continue;
            }
            if (!char.IsControl(key.KeyChar))
            {
                sb.Append(key.KeyChar);
                Console.Write("*");
            }
        }
        return sb.ToString();
    }

    private static async Task<bool> IsSignedInAsync(IPage page)
    {
        // Heuristics: presence of "Sign in" link vs account/profile menu.
        try
        {
            var signIn = page.GetByRole(AriaRole.Link, new() { NameRegex = new Regex("sign in", RegexOptions.IgnoreCase) });
            if (await signIn.CountAsync() > 0 && await signIn.First.IsVisibleAsync()) return false;
        }
        catch { /* ignore */ }

        try
        {
            // account menu / email indicator
            var account = page.Locator("[aria-label*='Account'], [aria-label*='Profile'], [data-testid*='Account'], a[href*='account']");
            if (await account.CountAsync() > 0) return true;
        }
        catch { /* ignore */ }

        // Fallback: cookie presence check via URL content
        var content = await page.ContentAsync();
        if (content.Contains("Sign out", StringComparison.OrdinalIgnoreCase) || content.Contains("My jobs", StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    private async Task<List<JobListing>> SearchListingsAsync(IPage page, CancellationToken ct)
    {
        // Build LinkedIn search URL (best-effort; LinkedIn URL formats change).
        var q = Uri.EscapeDataString(_config.TargetRole);
        var l = Uri.EscapeDataString(_config.Location);
        var fromAge = Math.Clamp(_config.PostedWithinDays, 1, 30);
        // LinkedIn: f_AL=true = Easy Apply, f_TPR=r604800 = past week
        var tpr = fromAge <= 1 ? "r86400" : fromAge <= 7 ? "r604800" : "r2592000";
        var url = $"{_config.LinkedInBaseUrl.TrimEnd('/')}/jobs/search/?keywords={q}&location={l}&f_TPR={tpr}&f_AL=true&sortBy=DD";

        Console.WriteLine("Searching: " + url);
        await page.GotoAsync(url, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        await page.WaitForTimeoutAsync(2000);
        await DismissPopupsAsync(page);

        var listings = new List<JobListing>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Paginate until we have enough.
        for (int pageNum = 0; pageNum < 5 && listings.Count < _config.MaxListings * 2; pageNum++)
        {
            ct.ThrowIfCancellationRequested();
            await CollectVisibleListingsAsync(page, listings, seen);

            if (listings.Count >= _config.MaxListings * 2) break;

            // Next page
            var next = page.Locator("a[data-testid='pagination-page-next'], a[aria-label='Next Page'], a[aria-label='Next']");
            if (await next.CountAsync() == 0 || !await next.First.IsVisibleAsync()) break;
            Console.WriteLine("Loading next results page...");
            await next.First.ClickAsync();
            await page.WaitForTimeoutAsync(2000);
            await DismissPopupsAsync(page);
        }

        return listings.Take(_config.MaxListings * 2).ToList();
    }

    private async Task CollectVisibleListingsAsync(IPage page, List<JobListing> listings, HashSet<string> seen)
    {
        // Try a few selector strategies for job cards (Indeed + LinkedIn).
        var cards = page.Locator("li[data-test='jobListing'], [data-test='jobListing'], .JobsList_jobListItem__wjTHv, article[data-test='jobListing'], .job_seen_beacon, a.tapItem, div.jobsearch-SerpJobCard, [data-testid='slider_item']");
        int count = 0;
        try { count = await cards.CountAsync(); } catch { count = 0; }

        for (int i = 0; i < count; i++)
        {
            try
            {
                var card = cards.Nth(i);
                var title = await FirstNonEmptyAsync(card,
                    "a[data-test='job-link']", "[data-test='job-title']", "h2.jobTitle span[title]", "h2.jobTitle a span", "h2 a span[title]", "a.jcs-JobTitle span", "h2.jobTitle");
                var company = await FirstNonEmptyAsync(card,
                    "[data-test='employer-name']", "span.EmployerProfile_compactEmployerName__9MGcV", "[data-testid='company-name']", "span.companyName");
                var location = await FirstNonEmptyAsync(card,
                    "[data-test='emp-location']", "[data-testid='text-location']", "div.companyLocation");

                string href = "";
                var link = card.Locator("a[data-test='job-link'], a.jobLink, a[href*='job-listing'], a.jcs-JobTitle, h2.jobTitle a, a[href*='jk='], a.tapItem").First;
                if (await link.CountAsync() > 0)
                    href = await link.GetAttributeAsync("href") ?? "";

                if (string.IsNullOrWhiteSpace(href))
                {
                    // sometimes the whole card is clickable and carries data-jk
                    var jk = await card.GetAttributeAsync("data-jk");
                    if (!string.IsNullOrWhiteSpace(jk))
                        href = $"{_config.LinkedInBaseUrl.TrimEnd('/')}/viewjob?jk={jk}";
                }

                if (string.IsNullOrWhiteSpace(href)) continue;
                var abs = ToAbsoluteUrl(href);
                var norm = CsvLogger.NormalizeUrl(abs);
                if (string.IsNullOrWhiteSpace(norm) || !seen.Add(norm)) continue;

                listings.Add(new JobListing
                {
                    Title = Clean(title),
                    Company = Clean(company),
                    Location = Clean(location),
                    Url = abs,
                    IsEasyApply = true // search was filtered to Easily apply
                });
            }
            catch { /* skip malformed card */ }
        }

        // Fallback: collect from any job links on page.
        if (listings.Count == 0)
        {
            var links = page.Locator("a[data-test='job-link'], a[href*='job-listing'], a[href*='/viewjob?jk='], a[href*='jk=']");
            var n = Math.Min(await links.CountAsync(), 30);
            for (int i = 0; i < n; i++)
            {
                try
                {
                    var a = links.Nth(i);
                    var href = await a.GetAttributeAsync("href") ?? "";
                    var abs = ToAbsoluteUrl(href);
                    var norm = CsvLogger.NormalizeUrl(abs);
                    if (string.IsNullOrWhiteSpace(norm) || !seen.Add(norm)) continue;
                    var title = Clean(await a.InnerTextAsync());
                    if (title.Length < 3) continue;
                    listings.Add(new JobListing { Title = title, Company = "(see posting)", Url = abs, IsEasyApply = true });
                }
                catch { }
            }
        }
    }

    private static async Task<string> FirstNonEmptyAsync(ILocator scope, params string[] selectors)
    {
        foreach (var sel in selectors)
        {
            try
            {
                var loc = scope.Locator(sel).First;
                if (await loc.CountAsync() == 0) continue;
                var txt = (await loc.InnerTextAsync()).Trim();
                if (!string.IsNullOrWhiteSpace(txt)) return txt;
                var title = await loc.GetAttributeAsync("title");
                if (!string.IsNullOrWhiteSpace(title)) return title!.Trim();
            }
            catch { }
        }
        return "";
    }

    private string ToAbsoluteUrl(string href)
    {
        if (string.IsNullOrWhiteSpace(href)) return "";
        if (href.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return href;
        if (href.StartsWith("//")) return "https:" + href;
        return _config.LinkedInBaseUrl.TrimEnd('/') + "/" + href.TrimStart('/');
    }

    private static string Clean(string s) => Regex.Replace((s ?? "").Replace("\n", " ").Replace("\r", " "), @"\s+", " ").Trim();

    private static async Task DismissPopupsAsync(IPage page)
    {
        // Cookie / popup banners - best effort.
        var candidates = new[]
        {
            "button:has-text('Accept all')",
            "button:has-text('Accept')",
            "button:has-text('I accept')",
            "button[aria-label='close']",
            "button[aria-label='Close']",
            "#onetrust-accept-btn-handler"
        };
        foreach (var sel in candidates)
        {
            try
            {
                var loc = page.Locator(sel).First;
                if (await loc.CountAsync() > 0 && await loc.IsVisibleAsync())
                    await loc.ClickAsync(new LocatorClickOptions { Timeout = 1000 });
            }
            catch { }
        }

        // Close Google sign-in / email signup modal if present.
        try
        {
            var close = page.Locator("button[aria-label='Close'], div[role='dialog'] button:has-text('close')").First;
            if (await close.CountAsync() > 0 && await close.IsVisibleAsync())
                await close.ClickAsync(new LocatorClickOptions { Timeout = 1000 });
        }
        catch { }
    }

    private static async Task<string> ExtractJobDescriptionAsync(IPage page)
    {
        var selectors = new[]
        {
            "#jobDescriptionText",
            "[data-testid='jobsearch-JobComponent-description']",
            ".jobsearch-jobDescriptionText",
            "#jobDescriptionText",
            "div#jobDescriptionText"
        };
        foreach (var sel in selectors)
        {
            try
            {
                var loc = page.Locator(sel).First;
                if (await loc.CountAsync() > 0)
                {
                    var text = await loc.InnerTextAsync();
                    if (!string.IsNullOrWhiteSpace(text) && text.Length > 50)
                        return Clean(text);
                }
            }
            catch { }
        }

        // Fallback: whole main content
        try
        {
            var main = page.Locator("main, #mosaic-provider-jobcards").First;
            if (await main.CountAsync() > 0) return Clean(await main.InnerTextAsync());
        }
        catch { }
        return "";
    }

    private async Task<bool> TryApplyAsync(IPage page, JobListing listing, string normalizedUrl, CancellationToken ct)
    {
        try
        {
            // Find Apply button (LinkedIn Easy Apply / Apply now)
            var apply = page.Locator(
                "button:has-text('Apply now'), button:has-text('Apply Now'), button:has-text('Easily apply'), a:has-text('Apply now'), " +
                "button[id*='LinkedInApplyButton'], .jobsearch-LinkedInApplyButton-newDesign button, button[contenthtml*='Apply']");
            if (await apply.CountAsync() == 0)
            {
                // Maybe on a viewjob page with different layout
                apply = page.Locator("button:has-text('Apply'), a:has-text('Apply')");
            }

            if (await apply.CountAsync() == 0)
            {
                Console.WriteLine("[SKIP] No 'Apply now' button found (may not be Easily Apply / external). Logged.");
                _logger.Append(new ApplicationLogEntry
                {
                    Company = listing.Company, RoleTitle = listing.Title, JobUrl = normalizedUrl,
                    Status = "Skipped", Notes = "No Apply now button found."
                });
                return false;
            }

            var applyBtn = apply.First;
            var label = "";
            try { label = (await applyBtn.InnerTextAsync()).Trim(); } catch { }
            Console.WriteLine($"Clicking apply button: '{label}'");
            await applyBtn.ClickAsync();
            await page.WaitForTimeoutAsync(2000);

            // If it opened a new tab (external apply), warn and skip submission.
            if (page.Context.Pages.Count > 1)
            {
                var newPage = page.Context.Pages.Last();
                var newUrl = newPage.Url;
                if (!newUrl.Contains("linkedin.", StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine($"[SKIP] External application site opened: {newUrl}");
                    Console.WriteLine("This tool only assists with LinkedIn Easy Apply flows. Please apply manually.");
                    _logger.Append(new ApplicationLogEntry
                    {
                        Company = listing.Company, RoleTitle = listing.Title, JobUrl = normalizedUrl,
                        Status = "Skipped", Notes = "External apply site: " + newUrl
                    });
                    await newPage.CloseAsync();
                    return false;
                }
            }

            // Walk through the LinkedIn apply wizard.
            return await CompleteApplicationWizardAsync(page, listing, normalizedUrl, ct);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[ERROR] Apply flow failed: {ex.Message}");
            _logger.Append(new ApplicationLogEntry
            {
                Company = listing.Company, RoleTitle = listing.Title, JobUrl = normalizedUrl,
                Status = "Failed", Notes = "Error: " + ex.Message
            });
            return false;
        }
    }

    private async Task<bool> CompleteApplicationWizardAsync(IPage page, JobListing listing, string normalizedUrl, CancellationToken ct)
    {
        // LinkedIn Easy Apply is a multi-step form. We iterate steps, filling what we can.
        for (int step = 0; step < 15; step++)
        {
            ct.ThrowIfCancellationRequested();
            await page.WaitForTimeoutAsync(1200);
            await DismissPopupsAsync(page);

            // Detect if we've reached a "Submit your application" / review step.
            var pageText = await SafeBodyTextAsync(page);
            bool isReview = Regex.IsMatch(pageText, @"\b(review|submit your application|please review)\b", RegexOptions.IgnoreCase);
            bool hasSubmit = await HasButtonAsync(page, "Submit your application", "Submit application", "Submit");

            if (isReview && hasSubmit)
            {
                Console.WriteLine();
                Console.WriteLine("*******************************************************");
                Console.WriteLine("  FINAL REVIEW SCREEN REACHED - HUMAN CONFIRMATION REQUIRED");
                Console.WriteLine("  I will NOT click Submit automatically.");
                Console.WriteLine("  Please review the answers in the browser, then:");
                Console.WriteLine("    - Click SUBMIT yourself in the browser, OR");
                Console.WriteLine("    - Close/cancel the application in the browser.");
                Console.WriteLine("*******************************************************");
                Console.Write("Type 'submitted' if you submitted it, or anything else to log as review-pending: ");
                var answer = Console.ReadLine()?.Trim().ToLowerInvariant();

                var status = answer == "submitted" ? "Applied" : "ReviewPending";
                _logger.Append(new ApplicationLogEntry
                {
                    Company = listing.Company, RoleTitle = listing.Title, JobUrl = normalizedUrl,
                    Status = status, Notes = $"Match {listing.MatchPercent}%. Stopped at review screen (human-in-the-loop)."
                });
                Console.WriteLine($"Logged as: {status}");
                return status == "Applied";
            }

            // Try to fill visible fields on this step.
            await FillCurrentStepAsync(page);

            // Look for Continue / Next / Review buttons (but NOT final Submit).
            var advanced = await ClickNextButtonAsync(page);
            if (!advanced)
            {
                // Maybe we need to answer something the bot couldn't detect, or it's a special step.
                Console.WriteLine("Could not find a Continue/Next button or the form needs manual input.");
                Console.WriteLine("Please complete this step in the browser, then press ENTER to continue (or type 'skip' to skip this job).");
                var input = Console.ReadLine()?.Trim().ToLowerInvariant();
                if (input == "skip")
                {
                    _logger.Append(new ApplicationLogEntry
                    {
                        Company = listing.Company, RoleTitle = listing.Title, JobUrl = normalizedUrl,
                        Status = "Skipped", Notes = "Manual skip during wizard."
                    });
                    // Try to close modal
                    await TryCloseModalAsync(page);
                    return false;
                }
                // User handled manually; loop again to detect next state.
            }
        }

        Console.WriteLine("[WARN] Wizard exceeded step limit; leaving for manual review.");
        _logger.Append(new ApplicationLogEntry
        {
            Company = listing.Company, RoleTitle = listing.Title, JobUrl = normalizedUrl,
            Status = "ReviewPending", Notes = "Wizard step limit reached; manual review needed."
        });
        return false;
    }

    private async Task FillCurrentStepAsync(IPage page)
    {
        // Upload resume if a file input is present and empty-ish.
        await TryUploadResumeAsync(page);

        // Fill text inputs / textareas based on labels.
        await FillTextFieldsAsync(page);

        // Answer radio/checkbox/dropdown questions.
        await AnswerQuestionsAsync(page);
    }

    private async Task TryUploadResumeAsync(IPage page)
    {
        try
        {
            var fileInputs = page.Locator("input[type='file']");
            var count = await fileInputs.CountAsync();
            if (count == 0) return;

            var resumePath = Path.GetFullPath(_config.ResumePath);
            for (int i = 0; i < count; i++)
            {
                var input = fileInputs.Nth(i);
                if (!await input.IsVisibleAsync())
                {
                    // Sometimes hidden but still usable.
                }
                try
                {
                    // Only set if no file already chosen (best effort: check nearby text)
                    await input.SetInputFilesAsync(resumePath);
                    Console.WriteLine($"  Uploaded resume: {Path.GetFileName(resumePath)}");
                    await page.WaitForTimeoutAsync(800);
                }
                catch { /* ignore individual input failures */ }
            }
        }
        catch { /* no file input */ }
    }

    private async Task FillTextFieldsAsync(IPage page)
    {
        // Handle common contact fields by label/placeholder/name.
        var fields = page.Locator("input[type='text'], input[type='tel'], input[type='email'], input[type='number'], input:not([type]) , textarea");
        int count = 0;
        try { count = await fields.CountAsync(); } catch { return; }

        for (int i = 0; i < count; i++)
        {
            try
            {
                var field = fields.Nth(i);
                if (!await field.IsVisibleAsync()) continue;
                if (!await field.IsEditableAsync()) continue;

                var current = await field.InputValueAsync();
                if (!string.IsNullOrWhiteSpace(current)) continue; // don't overwrite

                var label = await GetFieldLabelAsync(page, field);
                var nameAttr = (await field.GetAttributeAsync("name")) ?? "";
                var placeholder = (await field.GetAttributeAsync("placeholder")) ?? "";
                var type = (await field.GetAttributeAsync("type")) ?? "text";
                var hint = $"{label} {nameAttr} {placeholder}".ToLowerInvariant();

                var value = DetermineValueForField(hint, type);
                if (value == null) continue;

                await field.FillAsync(value);
                Console.WriteLine($"  Filled '{TrimForLog(label.Length > 0 ? label : nameAttr)}' = '{TrimForLog(value)}'");
                await page.WaitForTimeoutAsync(150);
            }
            catch { /* skip field */ }
        }
    }

    private string? DetermineValueForField(string hint, string type)
    {
        if (type == "email" || hint.Contains("email")) return _profile.Email;
        if (type == "tel" || hint.Contains("phone") || hint.Contains("mobile")) return _profile.Phone;
        if (hint.Contains("first name")) return _profile.FullName.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? _profile.FullName;
        if (hint.Contains("last name"))
        {
            var parts = _profile.FullName.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return parts.Length > 1 ? string.Join(" ", parts.Skip(1)) : _profile.FullName;
        }
        if (hint.Contains("full name") || hint.Contains("your name") || (hint.Contains("name") && !hint.Contains("company") && !hint.Contains("file")))
            return _profile.FullName;
        if (hint.Contains("city") || hint.Contains("location")) return string.IsNullOrWhiteSpace(_profile.Location) ? _config.Location : _profile.Location;
        if (hint.Contains("linkedin")) return null; // don't guess
        if (hint.Contains("website") || hint.Contains("portfolio")) return null;
        if (hint.Contains("experience") && hint.Contains("year"))
            return (_config.TotalExperienceYears > 0 ? _config.TotalExperienceYears : _profile.TotalExperienceYears).ToString("0.#");
        if (hint.Contains("notice") || hint.Contains("joining"))
            return string.IsNullOrWhiteSpace(_config.NoticePeriod) ? AskUser("Notice period (e.g. 30 days / Immediate): ") : _config.NoticePeriod;
        if (hint.Contains("ctc") || hint.Contains("salary") || hint.Contains("compensation") || hint.Contains("expected"))
        {
            if (hint.Contains("current"))
                return string.IsNullOrWhiteSpace(_config.CurrentCtc) ? AskUser("Current CTC (leave blank to skip): ", allowEmpty: true) : _config.CurrentCtc;
            return string.IsNullOrWhiteSpace(_config.ExpectedCtc) ? AskUser("Expected CTC (e.g. 18 LPA): ") : _config.ExpectedCtc;
        }
        if (hint.Contains("current company") || hint.Contains("employer")) return null; // don't guess

        return null;
    }

    private static string AskUser(string prompt, bool allowEmpty = false)
    {
        while (true)
        {
            Console.Write($"  [INPUT NEEDED] {prompt}");
            var val = Console.ReadLine() ?? "";
            if (allowEmpty || !string.IsNullOrWhiteSpace(val)) return val.Trim();
            Console.WriteLine("  Value required.");
        }
    }

    private static async Task<string> GetFieldLabelAsync(IPage page, ILocator field)
    {
        try
        {
            var id = await field.GetAttributeAsync("id");
            if (!string.IsNullOrWhiteSpace(id))
            {
                var label = page.Locator($"label[for='{id}']").First;
                if (await label.CountAsync() > 0)
                    return (await label.InnerTextAsync()).Trim();
            }
        }
        catch { }

        try
        {
            var aria = await field.GetAttributeAsync("aria-label");
            if (!string.IsNullOrWhiteSpace(aria)) return aria.Trim();
        }
        catch { }

        try
        {
            // closest label/container text
            var parentText = await field.EvaluateAsync<string>("el => { const p = el.closest('label,div,fieldset'); return p ? p.innerText.slice(0,120) : ''; }");
            return Clean(parentText ?? "");
        }
        catch { }

        return "";
    }

    private async Task AnswerQuestionsAsync(IPage page)
    {
        // Radio groups / question cards
        await AnswerRadioGroupsAsync(page);
        await AnswerSelectsAsync(page);
    }

    private async Task AnswerRadioGroupsAsync(IPage page)
    {
        try
        {
            // Fieldsets commonly wrap radio questions on LinkedIn.
            var fieldsets = page.Locator("fieldset");
            var count = await fieldsets.CountAsync();
            for (int i = 0; i < count; i++)
            {
                var fs = fieldsets.Nth(i);
                if (!await fs.IsVisibleAsync()) continue;

                // Skip if already answered
                var checkedRadio = fs.Locator("input[type='radio']:checked");
                if (await checkedRadio.CountAsync() > 0) continue;

                var legend = "";
                try { legend = Clean(await fs.Locator("legend").First.InnerTextAsync()); } catch { }
                if (string.IsNullOrWhiteSpace(legend)) continue;

                var options = fs.Locator("label");
                var optCount = await options.CountAsync();
                if (optCount == 0) continue;

                var optionLabels = new List<string>();
                for (int j = 0; j < optCount; j++)
                {
                    try { optionLabels.Add(Clean(await options.Nth(j).InnerTextAsync())); } catch { optionLabels.Add(""); }
                }

                var choice = ChooseOption(legend, optionLabels);
                if (choice >= 0 && choice < optCount)
                {
                    Console.WriteLine($"  Answered '{TrimForLog(legend)}' => '{optionLabels[choice]}'");
                    await options.Nth(choice).ClickAsync();
                    await page.WaitForTimeoutAsync(200);
                }
                else
                {
                    // Ask user
                    Console.WriteLine($"  [QUESTION] {legend}");
                    for (int j = 0; j < optionLabels.Count; j++) Console.WriteLine($"    {j + 1}. {optionLabels[j]}");
                    var ans = AskUser($"Choose 1-{optionLabels.Count} (or Enter to skip): ", allowEmpty: true);
                    if (int.TryParse(ans, out var pick) && pick >= 1 && pick <= optionLabels.Count)
                    {
                        await options.Nth(pick - 1).ClickAsync();
                        await page.WaitForTimeoutAsync(200);
                    }
                }
            }
        }
        catch { }
    }

    private int ChooseOption(string question, List<string> options)
    {
        var q = question.ToLowerInvariant();
        var opts = options.Select(o => o.ToLowerInvariant()).ToList();

        int IndexOf(params string[] needles)
        {
            for (int i = 0; i < opts.Count; i++)
                if (needles.Any(n => opts[i].Contains(n))) return i;
            return -1;
        }

        // Relocation
        if (q.Contains("relocat"))
        {
            bool yes = _config.Relocation.StartsWith("y", StringComparison.OrdinalIgnoreCase);
            return yes ? IndexOf("yes") : IndexOf("no");
        }

        // Sponsorship / work authorization / legally authorized
        if (q.Contains("authorized") || q.Contains("authorised") || q.Contains("legally") || q.Contains("right to work"))
        {
            // assume authorized in India
            return IndexOf("yes");
        }
        if (q.Contains("sponsorship") || q.Contains("visa"))
        {
            return IndexOf("no");
        }

        // Experience yes/no
        if (q.Contains("do you have") && (q.Contains("experience") || q.Contains("knowledge")))
        {
            // Try to infer from resume skills
            bool has = ResumeMentions(q);
            return has ? IndexOf("yes") : IndexOf("no");
        }

        // Driver's license / background check etc. - don't guess
        if (q.Contains("license") || q.Contains("background check") || q.Contains("drug")) return -1;

        // Gender / ethnicity / disability - never guess
        if (q.Contains("gender") || q.Contains("race") || q.Contains("ethnicity") || q.Contains("veteran") || q.Contains("disability")) return -1;

        return -1;
    }

    private bool ResumeMentions(string question)
    {
        var q = question.ToLowerInvariant();
        // check common skills mentioned in the question
        var checks = new[] { "c#", ".net", "asp.net", "mvc", "sql", "azure", "javascript", "jquery", "angular", "web api", "wcf", "entity framework", "git", "agile" };
        foreach (var c in checks)
        {
            if (q.Contains(c))
                return _profile.Skills.Any(s => s.Contains(c, StringComparison.OrdinalIgnoreCase)) || _profile.RawText.Contains(c, StringComparison.OrdinalIgnoreCase);
        }
        // Default: if asking about general .NET dev experience and we have 12 yrs, answer yes.
        if (q.Contains("experience") && _profile.TotalExperienceYears >= 3) return true;
        return false;
    }

    private async Task AnswerSelectsAsync(IPage page)
    {
        try
        {
            var selects = page.Locator("select");
            var count = await selects.CountAsync();
            for (int i = 0; i < count; i++)
            {
                var sel = selects.Nth(i);
                if (!await sel.IsVisibleAsync()) continue;
                var current = await sel.InputValueAsync();
                // skip if already selected to a non-empty/non-placeholder value
                if (!string.IsNullOrWhiteSpace(current) && current != "0" && !current.Equals("select", StringComparison.OrdinalIgnoreCase)) continue;

                var label = await GetFieldLabelAsync(page, sel);
                var hint = label.ToLowerInvariant();
                var options = await sel.Locator("option").AllInnerTextsAsync();
                if (options.Count == 0) continue;

                string? pick = null;
                if (hint.Contains("notice") || hint.Contains("joining"))
                    pick = BestMatchingOption(options, _config.NoticePeriod, "immediate", "30", "month");
                else if (hint.Contains("experience"))
                    pick = BestMatchingOption(options, ((int)Math.Round(_config.TotalExperienceYears > 0 ? _config.TotalExperienceYears : _profile.TotalExperienceYears)).ToString(), "10", "8", "5");
                else if (hint.Contains("country"))
                    pick = BestMatchingOption(options, "India");
                else if (hint.Contains("state"))
                    pick = BestMatchingOption(options, "Telangana");

                if (pick != null)
                {
                    try
                    {
                        await sel.SelectOptionAsync(new SelectOptionValue { Label = pick });
                        Console.WriteLine($"  Selected '{TrimForLog(label)}' => '{pick}'");
                    }
                    catch { }
                }
            }
        }
        catch { }
    }

    private static string? BestMatchingOption(IReadOnlyList<string> options, params string[] hints)
    {
        foreach (var hint in hints)
        {
            if (string.IsNullOrWhiteSpace(hint)) continue;
            var match = options.FirstOrDefault(o => o.Contains(hint, StringComparison.OrdinalIgnoreCase));
            if (match != null) return match;
        }
        return null;
    }

    private static async Task<bool> HasButtonAsync(IPage page, params string[] names)
    {
        foreach (var name in names)
        {
            try
            {
                var btn = page.GetByRole(AriaRole.Button, new() { NameRegex = new Regex("^" + Regex.Escape(name) + "$", RegexOptions.IgnoreCase) });
                if (await btn.CountAsync() > 0 && await btn.First.IsVisibleAsync()) return true;
            }
            catch { }
            try
            {
                var btn = page.Locator($"button:has-text('{name}')").First;
                if (await btn.CountAsync() > 0 && await btn.IsVisibleAsync()) return true;
            }
            catch { }
        }
        return false;
    }

    private static async Task<bool> ClickNextButtonAsync(IPage page)
    {
        // IMPORTANT: never click final submit. Only continue/review/next.
        string[] nextNames = ["Continue", "Next", "Review your application", "Review"];
        foreach (var name in nextNames)
        {
            try
            {
                // Prefer exact button match
                var btn = page.GetByRole(AriaRole.Button, new() { Name = name, Exact = false });
                var count = await btn.CountAsync();
                for (int i = 0; i < count; i++)
                {
                    var b = btn.Nth(i);
                    if (!await b.IsVisibleAsync()) continue;
                    var text = Clean(await b.InnerTextAsync());
                    // Safety: do not click submit
                    if (text.Contains("submit", StringComparison.OrdinalIgnoreCase)) continue;
                    if (text.Contains("continue", StringComparison.OrdinalIgnoreCase) || text.Contains("next", StringComparison.OrdinalIgnoreCase) || text.Contains("review", StringComparison.OrdinalIgnoreCase))
                    {
                        Console.WriteLine($"  Clicking: '{text}'");
                        await b.ClickAsync();
                        await page.WaitForTimeoutAsync(1500);
                        return true;
                    }
                }
            }
            catch { }
        }

        // Fallback selector
        try
        {
            var btn = page.Locator("button[type='submit'], button[data-testid*='continue'], button:has-text('Continue')").First;
            if (await btn.CountAsync() > 0 && await btn.IsVisibleAsync())
            {
                var text = Clean(await btn.InnerTextAsync());
                if (!text.Contains("submit your application", StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine($"  Clicking: '{text}'");
                    await btn.ClickAsync();
                    await page.WaitForTimeoutAsync(1500);
                    return true;
                }
            }
        }
        catch { }

        return false;
    }

    private static async Task<string> SafeBodyTextAsync(IPage page)
    {
        try { return await page.InnerTextAsync("body"); }
        catch { return ""; }
    }

    private static async Task TryCloseModalAsync(IPage page)
    {
        try
        {
            var close = page.Locator("button[aria-label='Close'], button:has-text('Exit'), button:has-text('Discard')").First;
            if (await close.CountAsync() > 0 && await close.IsVisibleAsync())
                await close.ClickAsync(new LocatorClickOptions { Timeout = 1000 });
        }
        catch { }
    }

    private static string TrimForLog(string s)
    {
        s = Clean(s);
        return s.Length > 60 ? s[..60] + "..." : s;
    }
}





