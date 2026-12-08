using GlassdoorAutoApply.Automation;
using GlassdoorAutoApply.Models;
using GlassdoorAutoApply.Services;

Console.OutputEncoding = System.Text.Encoding.UTF8;

Console.WriteLine("==============================================");
Console.WriteLine("  Glassdoor Auto-Apply (.NET) - Human-in-the-loop");
Console.WriteLine("==============================================");
Console.WriteLine();
Console.WriteLine("SAFETY: This tool will NOT click the final Submit button.");
Console.WriteLine("It stops on the review screen so you can verify and submit.");
Console.WriteLine();

// Resolve config path (first arg or ./config.json next to app)
var analyzeOnly = args.Any(a => a.Equals("--analyze-only", StringComparison.OrdinalIgnoreCase));
var dryRun = args.Any(a => a.Equals("--dry-run", StringComparison.OrdinalIgnoreCase));
var configArg = args.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal));
var configPath = configArg ?? Path.Combine(AppContext.BaseDirectory, "config.json");
// Also check working directory for convenience when running via `dotnet run`.
var localConfig = Path.Combine(Directory.GetCurrentDirectory(), "config.json");
if (configArg is null && File.Exists(localConfig)) configPath = localConfig;

var config = ConfigLoader.Load(configPath);

// Resolve relative paths against working directory, then base directory.
config.ResumePath = ResolvePath(config.ResumePath);
config.LogPath = ResolvePath(config.LogPath);
config.StorageStatePath = ResolvePath(config.StorageStatePath);

PrintConfig(config);

if (HasPlaceholderConfig(config))
{
    Console.WriteLine();
    Console.WriteLine("CONFIG REQUIRED: Please edit config.json and set at least:");
    Console.WriteLine("  - targetRole (e.g. \".NET Developer\")");
    Console.WriteLine("  - location (e.g. \"Hyderabad\" or \"Remote\")");
    Console.WriteLine("  - noticePeriod, expectedCtc, relocation");
    Console.WriteLine($"Config file: {Path.GetFullPath(configPath)}");
    return;
}

if (config.TotalExperienceYears <= 0)
{
    Console.WriteLine("Note: totalExperienceYears not set in config; will be inferred from the CV.");
}

var autoYes = args.Any(a => a.Equals("--yes", StringComparison.OrdinalIgnoreCase) || a.Equals("-y", StringComparison.OrdinalIgnoreCase));
if (!analyzeOnly && !autoYes)
{
    Console.Write("Proceed with this configuration? (y/n): ");
    var confirm = Console.ReadLine()?.Trim().ToLowerInvariant();
    if (confirm is not ("y" or "yes"))
    {
        Console.WriteLine("Aborted.");
        return;
    }
}

Console.WriteLine();
Console.WriteLine("Analyzing resume: " + config.ResumePath);
var analyzer = new ResumeAnalyzer();
ResumeProfile profile;
try
{
    profile = analyzer.Analyze(config.ResumePath);
}
catch (Exception ex)
{
    Console.WriteLine("Failed to analyze resume: " + ex.Message);
    Console.WriteLine("Make sure the PDF is readable and ResumePath is correct in config.json.");
    return;
}

// Allow config to override detected values.
if (config.TotalExperienceYears > 0) profile.TotalExperienceYears = config.TotalExperienceYears;

Console.WriteLine();
Console.WriteLine("---- Extracted CV Profile ----");
Console.WriteLine($"Name:       {profile.FullName}");
Console.WriteLine($"Email:      {profile.Email}");
Console.WriteLine($"Phone:      {profile.Phone}");
Console.WriteLine($"Location:   {profile.Location}");
Console.WriteLine($"Title:      {profile.CurrentTitle}");
Console.WriteLine($"Experience: {profile.TotalExperienceYears} years");
Console.WriteLine($"Skills:     {string.Join(", ", profile.Skills.Take(25))}{(profile.Skills.Count > 25 ? $" (+{profile.Skills.Count - 25} more)" : "")}");
Console.WriteLine($"Education:  {string.Join("; ", profile.Education)}");
Console.WriteLine("------------------------------");
Console.WriteLine();

if (string.IsNullOrWhiteSpace(profile.Email) || string.IsNullOrWhiteSpace(profile.Phone))
{
    Console.WriteLine("WARNING: Could not extract email/phone from the CV. The bot may ask you to fill them manually.");
}

var matcher = new JobMatcher();

if (analyzeOnly)
{
    Console.WriteLine();
    Console.WriteLine("ANALYZE-ONLY MODE: resume parsed successfully. No browser automation started.");
    var sampleJd = "Senior .NET Developer with 8+ years in C#, ASP.NET MVC, Web API, SQL Server, Entity Framework, JavaScript, Git, Agile. Azure is a plus.";
    var sample = matcher.Evaluate(profile, sampleJd);
    Console.WriteLine($"Sample JD match: {sample.Percent}% ({sample.Reason})");
    Console.WriteLine("Matched: " + string.Join(", ", sample.Matched.Take(12)));
    Console.WriteLine("Missing: " + string.Join(", ", sample.Missing.Take(12)));
    return;
}

var logger = new CsvLogger(config.LogPath);
Console.WriteLine("Log file: " + logger.PathOnDisk);
var alreadySeen = logger.GetAppliedOrSeenUrls();
Console.WriteLine($"Previously logged jobs (will be skipped): {alreadySeen.Count}");
Console.WriteLine();

var bot = new GlassdoorApplyBot(config, profile, logger, matcher);

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); Console.WriteLine("Cancellation requested..."); };

try
{
    if (dryRun) Console.WriteLine("DRY RUN: browser will open/search/match but you should not submit; review actions carefully.");
    await bot.RunAsync(cts.Token);
}
catch (OperationCanceledException)
{
    Console.WriteLine("Stopped by user.");
}
catch (Exception ex)
{
    Console.WriteLine("Fatal error: " + ex);
}

static string ResolvePath(string path)
{
    if (string.IsNullOrWhiteSpace(path)) return path;
    if (Path.IsPathRooted(path)) return Path.GetFullPath(path);

    var fromCwd = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), path));
    if (File.Exists(fromCwd) || Directory.Exists(fromCwd)) return fromCwd;

    var fromBase = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, path));
    if (File.Exists(fromBase) || Directory.Exists(fromBase)) return fromBase;

    // Default to CWD for new files (like log)
    return fromCwd;
}

static void PrintConfig(AppConfig c)
{
    Console.WriteLine("Config:");
    Console.WriteLine($"  Role:          {c.TargetRole}");
    Console.WriteLine($"  Location:      {c.Location}");
    Console.WriteLine($"  Glassdoor:        {c.GlassdoorBaseUrl}");
    Console.WriteLine($"  Max listings:  {c.MaxListings}");
    Console.WriteLine($"  Posted within: {c.PostedWithinDays} days");
    Console.WriteLine($"  Min match:     {c.MinMatchPercent}%");
    Console.WriteLine($"  Resume:        {c.ResumePath}");
    Console.WriteLine($"  Log:           {c.LogPath}");
    Console.WriteLine($"  Notice period: {c.NoticePeriod}");
    Console.WriteLine($"  Expected CTC:  {c.ExpectedCtc}");
    Console.WriteLine($"  Relocation:    {c.Relocation}");
    Console.WriteLine($"  Headless:      {c.Headless} (false recommended)");
    Console.WriteLine($"  Pause before submit: {c.PauseBeforeSubmit}");
    Console.WriteLine($"  Auto Google login:   {c.AutoLoginWithGoogle}");
    Console.WriteLine($"  Google email set:    {!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("INDEED_GOOGLE_EMAIL") ?? Environment.GetEnvironmentVariable("GOOGLE_EMAIL") ?? c.GoogleEmail)}");
    Console.WriteLine($"  Google password set: {!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("INDEED_GOOGLE_PASSWORD") ?? Environment.GetEnvironmentVariable("GOOGLE_PASSWORD") ?? c.GooglePassword)}");
}

static bool HasPlaceholderConfig(AppConfig c)
{
    // Consider unedited defaults as placeholders.
    var role = c.TargetRole?.Trim() ?? "";
    var loc = c.Location?.Trim() ?? "";
    bool rolePlaceholder = string.IsNullOrWhiteSpace(role)
        || role.Equals("Senior .NET Developer", StringComparison.OrdinalIgnoreCase)
        || role.Contains("YOUR TARGET ROLE", StringComparison.OrdinalIgnoreCase);
    bool locPlaceholder = string.IsNullOrWhiteSpace(loc)
        || loc.Contains("YOUR CITY", StringComparison.OrdinalIgnoreCase);

    // We only hard-block on missing role/location. Other fields are prompted when missing.
    return rolePlaceholder && locPlaceholder;
}


