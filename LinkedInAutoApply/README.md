# LinkedInAutoApply

Local C#/.NET + Playwright bot that reads your CV and assists with LinkedIn Easy Apply jobs.

## Safety / behavior
- Does **not** auto-click final Submit (stops for manual review).
- Skips duplicate job URLs already logged in `applied_jobs.csv`.
- By project rule for .NET roles: .NET/C# roles are not skipped by match threshold.

## Setup
1. Install .NET 10 SDK.
2. Install Playwright browsers:
   - `pwsh bin/Debug/net10.0/playwright.ps1 install` (after build)
3. Put your CV at `./resume.pdf` (or set `resumePath` in `config.json`).

## Run
```powershell
cd LinkedInAutoApply
dotnet run -- --yes
```

Analyze only:
```powershell
dotnet run -- --analyze-only
```

## Notes
- LinkedIn may require CAPTCHA/2FA/manual login. If Google SSO is blocked, complete sign-in manually in the opened browser.
- Use responsibly and follow LinkedIn terms.
