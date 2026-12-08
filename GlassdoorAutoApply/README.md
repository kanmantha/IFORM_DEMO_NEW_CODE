# Glassdoor Auto-Apply (.NET)

A C#/.NET console app that:
- analyzes your resume PDF to extract skills/experience/contact details
- searches Glassdoor (India) for a target role filtered to **Easily apply** + last 7 days
- reads each job description and computes a match score (skips if < 70%)
- opens the Glassdoor Easy Apply flow, fills common fields, and uploads your resume
- **STOPS before final Submit** (human-in-the-loop) so you can review and submit manually
- logs every job to `applied_jobs.csv` to avoid duplicates

> Important: Automated applying may conflict with Glassdoor's terms and may be blocked by anti-bot/CAPTCHA. Use responsibly. The tool is intentionally conservative (no auto-submit) and requires you to sign in manually.

## Prerequisites

- .NET 10 SDK (or change `TargetFramework` in `GlassdoorAutoApply.csproj` to your installed version)
- Microsoft Edge/Chrome not required; Playwright downloads its own Chromium
- Your resume PDF (already copied as `resume.pdf`)

## 1) Configure

Edit `config.json`:

```json
{
  "targetRole": "Senior .NET Developer",
  "location": "Hyderabad",
  "indeedBaseUrl": "https://in.glassdoor.co.in",
  "maxListings": 20,
  "postedWithinDays": 7,
  "minMatchPercent": 70,
  "resumePath": "./resume.pdf",
  "logPath": "./applied_jobs.csv",
  "noticePeriod": "30 days",
  "expectedCtc": "18 LPA",
  "currentCtc": "",
  "relocation": "Yes",
  "workAuthorization": "Authorized to work in India",
  "totalExperienceYears": 12,
  "headless": false,
  "slowMoMs": 75,
  "storageStatePath": "./.auth/indeed-state.json",
  "pauseBeforeSubmit": true
}
```

Key fields to set:
- `targetRole` - e.g. `.NET Developer`, `Technical Lead .NET`, `Full Stack .NET Developer`
- `location` - e.g. `Hyderabad`, `Bengaluru`, or `Remote`
- `noticePeriod` - e.g. `Immediate`, `15 days`, `30 days`
- `expectedCtc` - e.g. `18 LPA` (required if employers ask)
- `relocation` - `Yes` or `No`
- `maxListings` - number of postings to review (default 20)

## 2) Install Playwright browser (one-time)

From the `GlassdoorAutoApply` folder:

```powershell
dotnet build
pwsh bin/Debug/net10.0/playwright.ps1 install chromium
```

If `pwsh` is not installed, use:

```powershell
powershell -ExecutionPolicy Bypass -File bin/Debug/net10.0/playwright.ps1 install chromium
```

## 3) Run

```powershell
dotnet run
```

What happens:
1. The app extracts your CV details and prints them for confirmation.
2. A Chromium window opens on Glassdoor. If `autoLoginWithGoogle` is enabled, the app attempts Google sign-in using `INDEED_GOOGLE_EMAIL` / `INDEED_GOOGLE_PASSWORD` (or prompts at runtime). You may still need to complete CAPTCHA/2FA/passkey manually; the app then continues.
3. The app searches Glassdoor for the configured role/location with `Easily apply` + last 7 days.
4. For each posting (up to `maxListings`): it reads the JD, scores the match, and skips below 70%.
5. For matches: it clicks Apply, fills contact/known screening answers, uploads `resume.pdf`.
6. When it reaches the final review/submit screen it **stops and asks you to review**. You click Submit yourself.
7. Progress is appended to `applied_jobs.csv`.

## How matching works

- The resume analyzer extracts skills, experience, titles, education, and contact info from the PDF.
- The matcher compares JD-mentioned keywords against your CV skills and computes a % score.
- Jobs below `minMatchPercent` (default 70) are logged as `Skipped`.
- You can tune `KnownSkills` in `Services/ResumeAnalyzer.cs` and matching logic in `Services/JobMatcher.cs`.

## Human-in-the-loop & safety

- `pauseBeforeSubmit` is `true` by default and the code refuses to click the final "Submit your application" button.
- Ambiguous questions not covered by the CV/config are prompted in the console.
- The app does not store or enter your Glassdoor password.
- Session cookies are saved to `.auth/indeed-state.json` to avoid repeated logins (keep this file private).

## Logs / dedupe

`applied_jobs.csv` columns:
`Date,Company,RoleTitle,JobUrl,Status,Notes`

Statuses: `Applied`, `Skipped`, `ReviewPending`, `Failed`.
Re-running the app skips URLs already present in the log.

## Notes / limitations

- Glassdoor's DOM changes frequently; selectors may need adjustment (`Automation/GlassdoorApplyBot.cs`).
- Some "Easily apply" postings still redirect off-site; those are skipped.
- Custom employer questions vary widely; the bot fills common ones and pauses for unknowns.
- For best results run non-headless (`headless: false`) so you can intervene.

