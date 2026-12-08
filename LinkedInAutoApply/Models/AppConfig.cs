namespace LinkedInAutoApply.Models;

public sealed class AppConfig
{
    /// <summary>Target role to search for, e.g. ".NET Developer" or "Technical Lead .NET".</summary>
    public string TargetRole { get; set; } = "Senior .NET Developer";

    /// <summary>City name or "Remote".</summary>
    public string Location { get; set; } = "India";

    /// <summary>LinkedIn domain to use.</summary>
    public string LinkedInBaseUrl { get; set; } = "https://www.linkedin.com";

    /// <summary>Max number of listings to review.</summary>
    public int MaxListings { get; set; } = 20;

    /// <summary>Only consider jobs posted within this many days (LinkedIn filter: fromAge (best-effort)).</summary>
    public int PostedWithinDays { get; set; } = 7;

    /// <summary>Minimum match percentage (0-100) required to apply.</summary>
    public int MinMatchPercent { get; set; } = 70;

    /// <summary>Path to the resume/CV PDF. Relative to the app base directory or absolute.</summary>
    public string ResumePath { get; set; } = "./resume.pdf";

    /// <summary>CSV log file path.</summary>
    public string LogPath { get; set; } = "./applied_jobs.csv";

    /// <summary>Notice period answer, e.g. "30 days" / "Immediate".</summary>
    public string NoticePeriod { get; set; } = "";

    /// <summary>Expected CTC answer, e.g. "18 LPA".</summary>
    public string ExpectedCtc { get; set; } = "";

    /// <summary>Current CTC answer (optional, used if asked).</summary>
    public string CurrentCtc { get; set; } = "";

    /// <summary>Relocation answer: Yes/No.</summary>
    public string Relocation { get; set; } = "Yes";

    /// <summary>Willing to work remote/hybrid/on-site as applicable.</summary>
    public string WorkAuthorization { get; set; } = "Authorized to work in India";

    /// <summary>Total years of experience (overrides CV-detected value when set > 0).</summary>
    public decimal TotalExperienceYears { get; set; } = 0;

    /// <summary>Run browser headless. Default false so you can watch / intervene.</summary>
    public bool Headless { get; set; } = false;

    /// <summary>Slow motion delay (ms) between Playwright actions to appear more human.</summary>
    public int SlowMoMs { get; set; } = 75;

    /// <summary>Playwright storage state file to persist login session.</summary>
    public string StorageStatePath { get; set; } = "./.auth/linkedin-state.json";

    /// <summary>If true, the app will pause before submitting (RECOMMENDED/required by safety policy).</summary>
    public bool PauseBeforeSubmit { get; set; } = true;

    /// <summary>Attempt automatic Google sign-in on LinkedIn. Requires GOOGLE_EMAIL/GOOGLE_PASSWORD env vars (preferred) or config fields below.</summary>
    public bool AutoLoginWithGoogle { get; set; } = false;

    /// <summary>Google email for auto-login. Prefer environment variable LINKEDIN_GOOGLE_EMAIL.</summary>
    public string GoogleEmail { get; set; } = "";

    /// <summary>Google password for auto-login. Prefer environment variable LINKEDIN_GOOGLE_PASSWORD. Avoid storing passwords in plain text.</summary>
    public string GooglePassword { get; set; } = "";

    /// <summary>Path to Chrome/Edge executable to use (recommended for Google login reliability). Env var CHROME_PATH also supported.</summary>
    public string BrowserExecutablePath { get; set; } = "";

    /// <summary>Use a persistent browser profile (keeps Google session/cookies). Recommended: local profile folder.</summary>
    public bool UsePersistentBrowserProfile { get; set; } = true;

    /// <summary>Persistent browser profile directory.</summary>
    public string UserDataDir { get; set; } = "./.auth/chrome-profile";


    public void ResolvePathsRelativeTo(string baseDir)
    {
        ResumePath = Resolve(baseDir, ResumePath);
        LogPath = Resolve(baseDir, LogPath);
        StorageStatePath = Resolve(baseDir, StorageStatePath);
        UserDataDir = Resolve(baseDir, UserDataDir);
    }

    private static string Resolve(string baseDir, string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return path;
        return Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(baseDir, path));
    }
}


