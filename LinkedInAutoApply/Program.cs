using LinkedInAutoApply.Automation;
using LinkedInAutoApply.Models;
using LinkedInAutoApply.Services;
using Microsoft.Playwright;

Console.OutputEncoding = System.Text.Encoding.UTF8;

Console.WriteLine("==============================================");
Console.WriteLine("  LinkedIn Auto-Apply (.NET) - Human-in-the-loop");
Console.WriteLine("==============================================");
Console.WriteLine();
Console.WriteLine("SAFETY: This tool will NOT click the final Submit button.");
Console.WriteLine("It stops on the review screen so you can verify and submit.");
Console.WriteLine();

var analyzeOnly = args.Any(a => a.Equals("--analyze-only", StringComparison.OrdinalIgnoreCase));
var dryRun = args.Any(a => a.Equals("--dry-run", StringComparison.OrdinalIgnoreCase));
var configArg = args.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal));
var configPath = configArg ?? Path.Combine(AppContext.BaseDirectory, "config.json");
var localConfig = Path.Combine(Directory.GetCurrentDirectory(), "config.json");
if (configArg is null && File.Exists(localConfig))
    configPath = localConfig;

if (!File.Exists(configPath))
{
    Console.WriteLine($"Config not found: {configPath}");
    Console.WriteLine("A default config.json should be next to the executable. Copy/edit it and re-run.");
    return 1;
}

var config = ConfigLoader.Load(configPath);
config.ResolvePathsRelativeTo(Path.GetDirectoryName(Path.GetFullPath(configPath))!);

foreach (var arg in args)
{
    var idx = arg.IndexOf('=');
    if (idx <= 2 || !arg.StartsWith("--")) continue;
    var key = arg[2..idx].Trim();
    var val = arg[(idx + 1)..].Trim().Trim('"');
    switch (key.ToLowerInvariant())
    {
        case "targetrole": config.TargetRole = val; break;
        case "location": config.Location = val; break;
        case "maxlistings": if (int.TryParse(val, out var ml)) config.MaxListings = ml; break;
        case "minmatchpercent": if (int.TryParse(val, out var mm)) config.MinMatchPercent = mm; break;
        case "noticeperiod": config.NoticePeriod = val; break;
        case "expectedctc": config.ExpectedCtc = val; break;
        case "googleemail": config.GoogleEmail = val; break;
        case "googlepassword": config.GooglePassword = val; break;
    }
}

Console.WriteLine($"Config: {Path.GetFullPath(configPath)}");
Console.WriteLine($"Target role: {config.TargetRole}");
Console.WriteLine($"Location:    {config.Location}");
Console.WriteLine($"Max listings:{config.MaxListings} | Min match: {config.MinMatchPercent}% | Posted within days: {config.PostedWithinDays}");
Console.WriteLine($"Log file:    {config.LogPath}");
Console.WriteLine();

if (!File.Exists(config.ResumePath))
{
    Console.WriteLine($"ERROR: Resume not found at: {config.ResumePath}");
    return 1;
}

Console.WriteLine("Analyzing resume...");
var analyzer = new ResumeAnalyzer();
var profile = analyzer.Analyze(config.ResumePath);
PrintProfile(profile);

if (analyzeOnly)
{
    Console.WriteLine();
    Console.WriteLine("--analyze-only set. Exiting before browser automation.");
    return 0;
}

var logger = new CsvLogger(config.LogPath);
var matcher = new JobMatcher();

Console.WriteLine();
Console.WriteLine("Launching browser (local Playwright)...");
Console.WriteLine("If LinkedIn asks for login/2FA/CAPTCHA, complete it in the browser window.");
Console.WriteLine();

try
{
    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); Console.WriteLine("Cancellation requested..."); };

    var bot = new LinkedInApplyBot(config, profile, logger, matcher);
    await bot.RunAsync(cts.Token);
    return 0;
}
catch (PlaywrightException ex)
{
    Console.WriteLine();
    Console.WriteLine("PLAYWRIGHT ERROR: " + ex.Message);
    Console.WriteLine();
    Console.WriteLine("If browsers are not installed yet, run this once:");
    Console.WriteLine("  pwsh ./bin/Debug/net10.0/playwright.ps1 install");
    Console.WriteLine("Or install globally:");
    Console.WriteLine("  dotnet tool install --global Microsoft.Playwright.CLI");
    Console.WriteLine("  playwright install");
    return 2;
}
catch (Exception ex)
{
    Console.WriteLine("ERROR: " + ex);
    return 3;
}

static void PrintProfile(ResumeProfile p)
{
    Console.WriteLine("---- Resume Profile ----");
    Console.WriteLine($"Name:      {p.FullName}");
    Console.WriteLine($"Email:     {p.Email}");
    Console.WriteLine($"Phone:     {p.Phone}");
    Console.WriteLine($"Location:  {p.Location}");
    Console.WriteLine($"Title:     {p.CurrentTitle}");
    Console.WriteLine($"Experience:{p.TotalExperienceYears} years");
    Console.WriteLine($"Skills:    {string.Join(", ", p.Skills.Take(30))}{(p.Skills.Count > 30 ? " ..." : "")}");
    Console.WriteLine($"Titles:    {string.Join(", ", p.JobTitles.Take(8))}");
    Console.WriteLine($"Education: {string.Join(" | ", p.Education)}");
    Console.WriteLine("------------------------");
}
