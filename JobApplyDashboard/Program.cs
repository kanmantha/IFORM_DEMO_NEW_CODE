using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(o => { o.LoginPath = "/login"; o.LogoutPath = "/logout"; o.Cookie.Name = "jobapply.auth"; o.Cookie.HttpOnly = true; o.SlidingExpiration = true; o.ExpireTimeSpan = TimeSpan.FromHours(8); });
builder.Services.AddAuthorization(o => o.AddPolicy("AdminOnly", p => p.RequireRole("Admin")));
var app = builder.Build();
var port = Environment.GetEnvironmentVariable("PORT");
if (!string.IsNullOrWhiteSpace(port)) app.Urls.Add($"http://0.0.0.0:{port}");
app.UseAuthentication();
app.UseAuthorization();

var userStore = new UserStore(Path.Combine(AppContext.BaseDirectory, "users.json"), Path.Combine(Directory.GetCurrentDirectory(), "users.json"));
userStore.EnsureSeedAdmin();

static bool IsAuth(HttpContext ctx) => ctx.User.Identity?.IsAuthenticated == true;
static bool IsAdmin(HttpContext ctx) => ctx.User.IsInRole("Admin");
static IResult Page(string html, int status = 200) => Results.Content(html, "text/html; charset=utf-8", statusCode: status);
static string Enc(string? s) => System.Net.WebUtility.HtmlEncode(s ?? "");

app.MapGet("/health", () => Results.Ok(new { ok = true, service = "job-apply-dashboard", utc = DateTime.UtcNow }));

static string UploadedResumePath() => Path.Combine(AppContext.BaseDirectory, "data", "resume.pdf");
static string ResolveResumePath() {
    var uploaded = UploadedResumePath();
    var candidates = new List<string> {
        uploaded,
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "resume.pdf")),
        Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "resume.pdf")),
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "IndeedAutoApply", "resume.pdf")),
        Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "..", "IndeedAutoApply", "resume.pdf")),
        Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "IndeedAutoApply", "resume.pdf")),
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "GlassdoorAutoApply", "resume.pdf")),
        Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "..", "GlassdoorAutoApply", "resume.pdf")),
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "LinkedInAutoApply", "resume.pdf")),
        Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "..", "LinkedInAutoApply", "resume.pdf")),
        @"C:\Resume\CV_vinod reddy kanmanthareddy.pdf"
    };
    foreach (var c in candidates) if (File.Exists(c)) return c;
    return uploaded;
}

static async Task<IResult> SaveUploadedResumeAsync(HttpContext ctx) {
    if (!IsAuth(ctx)) return Results.Redirect("/login");
    var form = await ctx.Request.ReadFormAsync();
    var file = form.Files["resume"];
    if (file is null || file.Length == 0) return Results.Redirect("/?msg=" + Uri.EscapeDataString("Please choose a PDF resume to upload."));
    var ext = Path.GetExtension(file.FileName);
    if (!ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase)) return Results.Redirect("/?msg=" + Uri.EscapeDataString("Only PDF resumes are supported."));
    if (file.Length > 10 * 1024 * 1024) return Results.Redirect("/?msg=" + Uri.EscapeDataString("Resume file is too large (max 10 MB)."));

    var dataDir = Path.Combine(AppContext.BaseDirectory, "data");
    Directory.CreateDirectory(dataDir);
    var mainPath = Path.Combine(dataDir, "resume.pdf");
    await using (var fs = File.Create(mainPath)) { await file.CopyToAsync(fs); }

    // also copy to workspace root resume.pdf for convenience
    try { File.Copy(mainPath, Path.Combine(AppContext.BaseDirectory, "resume.pdf"), overwrite: true); } catch { }

    var copied = new List<string>();
    foreach (var name in new[] { "IndeedAutoApply", "GlassdoorAutoApply", "LinkedInAutoApply" }) {
        try {
            var dir = ResolveBase(name);
            if (!Directory.Exists(dir)) continue;
            var dest = Path.Combine(dir, "resume.pdf");
            File.Copy(mainPath, dest, overwrite: true);
            copied.Add(name.Replace("AutoApply", ""));
        } catch { }
    }
    var note = copied.Count > 0
        ? $"Resume uploaded. Copied to: {string.Join(", ", copied)}. This resume will be used for local bot runs."
        : "Resume uploaded to dashboard storage. On Render this is temporary (ephemeral) and bots cannot run here; for local auto-apply copy this resume into IndeedAutoApply/GlassdoorAutoApply/LinkedInAutoApply folders.";
    return Results.Redirect("/?msg=" + Uri.EscapeDataString(note));
}

// CV preview/download endpoints intentionally removed (browser PDF handling caused unwanted download prompts).
app.MapGet("/login", (HttpContext ctx) => IsAuth(ctx) ? Results.Redirect("/") : Page(LoginPage()));
app.MapGet("/register", (HttpContext ctx) => IsAuth(ctx) ? Results.Redirect("/") : Page(RegisterPage()));
app.MapPost("/register", async (HttpContext ctx) => {
    var form = await ctx.Request.ReadFormAsync();
    var username = (form["username"].ToString() ?? "").Trim();
    var displayName = (form["displayName"].ToString() ?? "").Trim();
    var password = form["password"].ToString() ?? "";
    var confirm = form["confirmPassword"].ToString() ?? "";
    var googleEmail = (form["googleEmail"].ToString() ?? "").Trim();
    if (!string.Equals(password, confirm, StringComparison.Ordinal)) return Page(RegisterPage("Passwords do not match.", username, displayName, googleEmail), 400);
    var msg = userStore.CreateUser(username, displayName, password, "User", googleEmail);
    if (!msg.Equals("User created.", StringComparison.OrdinalIgnoreCase)) return Page(RegisterPage(msg, username, displayName, googleEmail), 400);
    var user = userStore.Validate(username, password);
    if (user is null) return Results.Redirect("/login?msg=" + Uri.EscapeDataString("Account created. Please login."));
    var claims = new List<Claim> { new(ClaimTypes.Name, user.Username), new(ClaimTypes.Role, user.Role), new("displayName", user.DisplayName ?? user.Username) };
    var props = new AuthenticationProperties { IsPersistent = true, ExpiresUtc = DateTimeOffset.UtcNow.AddDays(30), AllowRefresh = true };
    await ctx.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme)), props);
    return Results.Redirect("/?msg=" + Uri.EscapeDataString("Account created. Welcome!"));
});
app.MapPost("/login", async (HttpContext ctx) => {
    var form = await ctx.Request.ReadFormAsync();
    var username = (form["username"].ToString() ?? "").Trim();
    var password = form["password"].ToString() ?? "";
    var rememberMe = string.Equals(form["rememberMe"].ToString(), "on", StringComparison.OrdinalIgnoreCase) || string.Equals(form["rememberMe"].ToString(), "true", StringComparison.OrdinalIgnoreCase);
    var user = userStore.Validate(username, password);
    if (user is null) return Page(LoginPage("Invalid username or password.", username), 401);
    var claims = new List<Claim> { new(ClaimTypes.Name, user.Username), new(ClaimTypes.Role, user.Role), new("displayName", user.DisplayName ?? user.Username) };
    var props = new AuthenticationProperties { IsPersistent = rememberMe, ExpiresUtc = rememberMe ? DateTimeOffset.UtcNow.AddDays(30) : DateTimeOffset.UtcNow.AddHours(8), AllowRefresh = true };
    await ctx.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme)), props);
    return Results.Redirect("/");
});
app.MapPost("/logout", async (HttpContext ctx) => { await ctx.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme); return Results.Redirect("/login"); });
app.MapGet("/", (HttpContext ctx) => IsAuth(ctx) ? Page(DashboardPage(ctx, userStore)) : Results.Redirect("/login"));
app.MapGet("/applications", (HttpContext ctx) => IsAuth(ctx) ? Page(ApplicationsPage(ctx, userStore, ctx.Request.Query["app"].ToString(), ctx.Request.Query["status"].ToString())) : Results.Redirect("/login"));

app.MapPost("/applications/status", async (HttpContext ctx) => {
    if (!IsAuth(ctx)) return Results.Redirect("/login");
    var f = await ctx.Request.ReadFormAsync();
    var appName = f["app"].ToString() ?? "IndeedAutoApply";
    var jobUrl = f["jobUrl"].ToString() ?? "";
    var date = f["date"].ToString() ?? "";
    var newStatus = f["newStatus"].ToString() ?? "Applied";
    var ret = f["return"].ToString();
    var msg = UpdateCsvStatus(appName, jobUrl, date, newStatus, ctx.User.Identity?.Name ?? "user");
    var dest = string.IsNullOrWhiteSpace(ret) ? "/applications" : ret;
    var sep = dest.Contains('?') ? "&" : "?";
    return Results.Redirect(dest + sep + "msg=" + Uri.EscapeDataString(msg));
});
app.MapPost("/applications/reapply-skipped", async (HttpContext ctx) => {
    if (!IsAuth(ctx)) return Results.Redirect("/login");
    var f = await ctx.Request.ReadFormAsync();
    var scope = (f["scope"].ToString() ?? "filtered").Trim();
    var app = (f["app"].ToString() ?? "all").Trim();
    var ret = f["return"].ToString();
    // determine date/source filters from return url when scope=filtered
    string filterApp = app; string filterDate = "";
    if (scope.Equals("filtered", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate("http://local" + (ret.StartsWith("/") ? ret : "/applications"), UriKind.Absolute, out var ru)) {
        var q = System.Web.HttpUtility.ParseQueryString(ru.Query);
        var qApp = (q["app"] ?? app ?? "all").Trim();
        if (qApp is "all" or "IndeedAutoApply" or "GlassdoorAutoApply" or "LinkedInAutoApply") filterApp = qApp;
        filterDate = q["date"] ?? "";
    } else if (scope.Equals("all", StringComparison.OrdinalIgnoreCase)) {
        filterApp = "all"; filterDate = "";
    }
    var msg = BulkReapplySkipped(filterApp, filterDate, ctx.User.Identity?.Name ?? "user");
    var dest = string.IsNullOrWhiteSpace(ret) ? "/applications" : ret;
    var sep = dest.Contains('?') ? "&" : "?";
    return Results.Redirect(dest + sep + "msg=" + Uri.EscapeDataString(msg));
});
app.MapGet("/users", (HttpContext ctx) => {
    if (!IsAuth(ctx)) return Results.Redirect("/login");
    if (!IsAdmin(ctx)) return Results.Redirect("/?msg=" + Uri.EscapeDataString("Admin access required."));
    return Page(UsersPage(ctx, userStore, ctx.Request.Query["msg"].ToString()));
});
app.MapPost("/users/create", async (HttpContext ctx) => {
    if (!IsAuth(ctx) || !IsAdmin(ctx)) return Results.Redirect("/login");
    var f = await ctx.Request.ReadFormAsync();
    var msg = userStore.CreateUser(f["username"].ToString() ?? "", f["displayName"].ToString() ?? "", f["password"].ToString() ?? "", f["role"].ToString() ?? "User");
    return Results.Redirect("/users?msg=" + Uri.EscapeDataString(msg));
});
app.MapPost("/users/delete", async (HttpContext ctx) => {
    if (!IsAuth(ctx) || !IsAdmin(ctx)) return Results.Redirect("/login");
    var f = await ctx.Request.ReadFormAsync();
    var msg = userStore.DeleteUser(f["username"].ToString() ?? "", ctx.User.Identity?.Name ?? "");
    return Results.Redirect("/users?msg=" + Uri.EscapeDataString(msg));
});
app.MapPost("/users/role", async (HttpContext ctx) => {
    if (!IsAuth(ctx) || !IsAdmin(ctx)) return Results.Redirect("/login");
    var f = await ctx.Request.ReadFormAsync();
    var msg = userStore.SetRole(f["username"].ToString() ?? "", f["role"].ToString() ?? "User", ctx.User.Identity?.Name ?? "");
    return Results.Redirect("/users?msg=" + Uri.EscapeDataString(msg));
});
app.MapPost("/users/reset-password", async (HttpContext ctx) => {
    if (!IsAuth(ctx) || !IsAdmin(ctx)) return Results.Redirect("/login");
    var f = await ctx.Request.ReadFormAsync();
    var msg = userStore.ResetPassword(f["username"].ToString() ?? "", f["password"].ToString() ?? "");
    return Results.Redirect("/users?msg=" + Uri.EscapeDataString(msg));
});

app.MapGet("/reports", (HttpContext ctx) => IsAuth(ctx) ? Page(ReportsPage(ctx, userStore)) : Results.Redirect("/login"));
app.MapGet("/local-run", (HttpContext ctx) => IsAuth(ctx) ? Page(LocalRunPage(ctx, userStore)) : Results.Redirect("/login"));
app.MapGet("/profile", (HttpContext ctx) => IsAuth(ctx) ? Page(ProfilePage(ctx, userStore, ctx.Request.Query["msg"].ToString())) : Results.Redirect("/login"));
app.MapPost("/profile", async (HttpContext ctx) => {
    if (!IsAuth(ctx)) return Results.Redirect("/login");
    var f = await ctx.Request.ReadFormAsync();
    var remember = string.Equals(f["rememberGooglePassword"].ToString(), "true", StringComparison.OrdinalIgnoreCase) || string.Equals(f["rememberGooglePassword"].ToString(), "on", StringComparison.OrdinalIgnoreCase);
    var clear = string.Equals(f["clearGooglePassword"].ToString(), "true", StringComparison.OrdinalIgnoreCase) || string.Equals(f["clearGooglePassword"].ToString(), "on", StringComparison.OrdinalIgnoreCase);
    var msg = userStore.UpdateProfile(ctx.User.Identity?.Name ?? "", f["displayName"].ToString() ?? "", f["googleEmail"].ToString() ?? "", f["googlePassword"].ToString() ?? "", remember, clear);
    return Results.Redirect("/profile?msg=" + Uri.EscapeDataString(msg));
});
app.MapPost("/profile/password", async (HttpContext ctx) => {
    if (!IsAuth(ctx)) return Results.Redirect("/login");
    var f = await ctx.Request.ReadFormAsync();
    var msg = userStore.ChangePassword(ctx.User.Identity?.Name ?? "", f["currentPassword"].ToString() ?? "", f["newPassword"].ToString() ?? "");
    return Results.Redirect("/profile?msg=" + Uri.EscapeDataString(msg));
});

app.MapGet("/resume/upload", () => Results.Redirect("/?msg=" + Uri.EscapeDataString("Use the Upload Resume form on the dashboard.")));
app.MapPost("/resume/upload", async (HttpContext ctx) => {
    try { return await SaveUploadedResumeAsync(ctx); }
    catch (Exception ex) { return Results.Redirect("/?msg=" + Uri.EscapeDataString("Resume upload failed: " + ex.Message)); }
});

static bool IsHostedEnvironment() =>
    !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("RENDER")) ||
    !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("RENDER_SERVICE_ID"));

static string? FindBotProjectDir(string appName)
{
    var baseDir = AppContext.BaseDirectory;
    var candidates = new[] {
        Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", appName)),
        Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "..", appName)),
        Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), appName)),
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", appName))
    };
    return candidates.FirstOrDefault(d => Directory.Exists(d) && File.Exists(Path.Combine(d, appName + ".csproj")));
}

static bool CanLaunchLocalBots() =>
    !IsHostedEnvironment() && (FindBotProjectDir("IndeedAutoApply") != null || FindBotProjectDir("GlassdoorAutoApply") != null || FindBotProjectDir("LinkedInAutoApply") != null);

static string RunBot(string appName, string googleEmail, string googlePassword)
{
    try
    {
        if (IsHostedEnvironment())
            return "Hosted mode (Render): this server cannot open a browser on your PC, so auto-apply cannot run here. To run it: on your Windows PC open the project folder and run start-dashboard.cmd (or: dotnet run --project JobApplyDashboard --urls http://localhost:5080), then open http://localhost:5080 and click Apply. Render is for resume/log/status management only.";

        var projectDir = FindBotProjectDir(appName);
        if (projectDir is null)
            return $"ERROR: {appName} project folder not found on this machine. The auto-apply bot must run locally. Download/run the workspace on your PC and start the dashboard from there.";

        var logsDir = Path.Combine(AppContext.BaseDirectory, "run-logs");
        Directory.CreateDirectory(logsDir);
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var logPath = Path.Combine(logsDir, $"{appName}-{stamp}.log");
        var launcherPath = Path.Combine(logsDir, $"{appName}-{stamp}.cmd");

        static string EscBat(string? v) => (v ?? "").Replace("^", "^^").Replace("&", "^&").Replace("|", "^|").Replace("<", "^<").Replace(">", "^>").Replace("%", "%%").Replace("\"", "^\"");
        var emailLine = string.IsNullOrWhiteSpace(googleEmail) ? "" : $"set \"GOOGLE_EMAIL={EscBat(googleEmail.Trim())}\"";
        var passLine = string.IsNullOrWhiteSpace(googlePassword) ? "" : $"set \"GOOGLE_PASSWORD={EscBat(googlePassword)}\"";
        var script = "@echo off\r\n"
            + $"cd /d \"{projectDir}\"\r\n"
            + "set \"DOTNET_NOLOGO=1\"\r\n"
            + (emailLine.Length > 0 ? emailLine + "\r\n" : "")
            + (passLine.Length > 0 ? passLine + "\r\n" : "")
            + $"echo Starting {appName}...\r\n"
            + "dotnet run\r\n"
            + "echo.\r\n"
            + "echo Bot process finished. Press any key to close.\r\n"
            + "pause >nul\r\n";
        File.WriteAllText(launcherPath, script, Encoding.UTF8);

        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c start \"\" \"{launcherPath}\"",
            WorkingDirectory = projectDir,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        System.Diagnostics.Process.Start(psi);
        return $"STARTED: {appName} launch requested. A console window should open. Complete Google sign-in/CAPTCHA there if prompted. If no window appears, double-click this file: {launcherPath} . Manual fallback: open cmd, run: cd /d \"{projectDir}\" && dotnet run";
    }
    catch (Exception ex)
    {
        return $"ERROR launching {appName}: {ex.Message}";
    }
}

static IResult RunPage(string title, string msg) {
    var safeMsg = Enc(msg);
    var safeTitle = Enc(title);
    var lower = (msg ?? "").ToLowerInvariant();
    var isError = lower.StartsWith("error") || lower.Contains("hosted mode") || lower.Contains("cannot run");
    var head = isError ? "" : $"<meta http-equiv='refresh' content=\"4;url='/?msg={Uri.EscapeDataString(msg)}'\"/>";
    var icon = isError ? "<div style='font-size:34px;margin-bottom:10px'>??</div>" : "<div class='spin'></div>";
    var sub = isError
        ? "<p class='muted' style='margin:0'>Auto-apply bots open a real browser and can run only on your local Windows PC (not on Render). Run <code>start-dashboard.cmd</code> on your PC, open <code>http://localhost:5080</code>, then click Apply.</p>"
        : "<p class='muted' style='margin:0'>Launching in a separate process on this PC... if Google asks for 2FA/CAPTCHA, complete it in the opened browser. The bot stops before final Submit.</p>";
    var html = "<!doctype html><html><head><meta charset='utf-8'/><meta name='viewport' content='width=device-width,initial-scale=1'/>" +
        head +
        $"<title>{safeTitle}</title><style>body{{font-family:'Segoe UI',Arial,sans-serif;background:#f6f8fb;margin:0;display:flex;min-height:100vh;align-items:center;justify-content:center;color:#1f2937}}.card{{background:#fff;padding:28px;border-radius:16px;box-shadow:0 10px 30px rgba(15,23,42,.08);max-width:720px;width:92%}}.spin{{width:42px;height:42px;border:4px solid #e5e7eb;border-top-color:#2563eb;border-radius:50%;animation:sp 1s linear infinite;margin:0 0 14px}}@keyframes sp{{to{{transform:rotate(360deg)}}}}.muted{{color:#6b7280}}.msg{{background:#f8fafc;border:1px solid #e5e7eb;padding:12px;border-radius:10px;white-space:pre-wrap}}</style></head>" +
        $"<body><div class='card'>{icon}<h2 style='margin:0 0 10px'>{safeTitle}</h2><div class='msg' style='margin:0 0 10px'>{safeMsg}</div>{sub}<p style='margin-top:16px'><a href='/?msg={Uri.EscapeDataString(msg)}'>Go to dashboard now</a></p></div></body></html>";
    return Results.Content(html, "text/html");
}

static (string email, string password, string note) ResolveGoogleCreds(UserStore store, HttpContext ctx, string passwordFromForm)
{
    var email = store.GetUser(ctx.User.Identity?.Name ?? "")?.GoogleEmail ?? "";
    if (!string.IsNullOrWhiteSpace(passwordFromForm)) return (email, passwordFromForm, "Using password entered in dashboard (not stored).");
    var saved = store.GetGooglePassword(ctx.User.Identity?.Name ?? "");
    if (!string.IsNullOrWhiteSpace(saved)) return (email, saved, "Using saved Google password from local profile (protected).");
    return (email, "", "No Google password provided/saved; bot may prompt or stop at Google login.");
}

app.MapPost("/run/indeed", async (HttpContext ctx) => {
    if (!IsAuth(ctx)) return Results.Redirect("/login");
    var pwd = "";
    if (ctx.Request.HasFormContentType) { var f = await ctx.Request.ReadFormAsync(); pwd = f["googlePassword"].ToString() ?? ""; }
    var creds = ResolveGoogleCreds(userStore, ctx, pwd);
    var msg = RunBot("IndeedAutoApply", creds.email, creds.password) + " " + creds.note;
    return RunPage("Launching Indeed Bot", msg);
});
app.MapPost("/run/glassdoor", async (HttpContext ctx) => {
    if (!IsAuth(ctx)) return Results.Redirect("/login");
    var pwd = "";
    if (ctx.Request.HasFormContentType) { var f = await ctx.Request.ReadFormAsync(); pwd = f["googlePassword"].ToString() ?? ""; }
    var creds = ResolveGoogleCreds(userStore, ctx, pwd);
    var msg = RunBot("GlassdoorAutoApply", creds.email, creds.password) + " " + creds.note;
    return RunPage("Launching Glassdoor Bot", msg);
});
app.MapPost("/run/linkedin", async (HttpContext ctx) => {
    if (!IsAuth(ctx)) return Results.Redirect("/login");
    var pwd = "";
    if (ctx.Request.HasFormContentType) { var f = await ctx.Request.ReadFormAsync(); pwd = f["googlePassword"].ToString() ?? ""; }
    var creds = ResolveGoogleCreds(userStore, ctx, pwd);
    var msg = RunBot("LinkedInAutoApply", creds.email, creds.password) + " " + creds.note;
    return RunPage("Launching LinkedIn Bot", msg);
});

app.MapGet("/run/logs", (HttpContext ctx) => {
    if (!IsAuth(ctx)) return Results.Redirect("/login");
    var dir = Path.Combine(AppContext.BaseDirectory, "run-logs");
    Directory.CreateDirectory(dir);
    var files = Directory.GetFiles(dir, "*.log").OrderByDescending(f => f).Take(10).ToList();
    var body = "<div class='card'><h3 class='section-title'>Bot Run Logs</h3><p class='small'>Latest local bot launch logs (includes errors if the bot window closed).</p>" +
        (files.Count==0 ? "<div class='muted'>No logs yet.</div>" : "<ul>" + string.Join("", files.Select(f => $"<li><a href='/run/logs/view?name={Uri.EscapeDataString(Path.GetFileName(f))}'>{Enc(Path.GetFileName(f))}</a></li>")) + "</ul>") +
        "<div style='margin-top:12px'><a class='btn' href='/'>Back to dashboard</a></div></div>";
    return Page(Layout(ctx, userStore, "Bot Logs", "dash", body));
});
app.MapGet("/run/logs/view", (HttpContext ctx) => {
    if (!IsAuth(ctx)) return Results.Redirect("/login");
    var name = Path.GetFileName(ctx.Request.Query["name"].ToString() ?? "");
    var path = Path.Combine(AppContext.BaseDirectory, "run-logs", name);
    if (string.IsNullOrWhiteSpace(name) || !File.Exists(path)) return Results.Redirect("/run/logs");
    var text = File.ReadAllText(path);
    if (text.Length > 20000) text = text[^20000..];
    var body = $"<div class='card'><h3 class='section-title'>Bot Run Log</h3><div class='small' style='margin-bottom:10px'>{Enc(name)}</div><pre style='white-space:pre-wrap;background:#0f172a;color:#e2e8f0;padding:14px;border-radius:10px;max-height:70vh;overflow:auto'>{Enc(text)}</pre><div style='margin-top:12px;display:flex;gap:8px'><a class='btn' href='/run/logs'>All logs</a><a class='btn' href='/'>Dashboard</a></div></div>";
    return Page(Layout(ctx, userStore, "Bot Log", "dash", body));
});

app.MapGet("/run/indeed", () => Results.Redirect("/?msg=" + Uri.EscapeDataString("Use the 'Apply on Indeed (Launch Bot)' button on the dashboard (POST action).")));
app.MapGet("/run/glassdoor", () => Results.Redirect("/?msg=" + Uri.EscapeDataString("Use the 'Apply on Glassdoor (Launch Bot)' button on the dashboard (POST action).")));

app.MapGet("/api/summary", (HttpContext ctx) => IsAuth(ctx) ? Results.Ok(GetSummary()) : Results.Unauthorized());
app.Run();

static object[] GetSummary() {
    object S(string name) {
        var log = ResolveLogPath(name);
        if (!File.Exists(log)) return new { app = name, exists = false, total = 0, applied = 0, skipped = 0, pending = 0, failed = 0, log };
        var rows = ReadCsv(log);
        int C(string s) => rows.Count(r => string.Equals(r.GetValueOrDefault("Status",""), s, StringComparison.OrdinalIgnoreCase));
        var last = rows.LastOrDefault()?.GetValueOrDefault("Date", "");
        return new { app = name, exists = true, total = rows.Count, applied = C("Applied"), skipped = C("Skipped"), pending = C("ReviewPending"), failed = C("Failed"), lastActivity = last, log };
    }
    return new[] { S("IndeedAutoApply"), S("GlassdoorAutoApply"), S("LinkedInAutoApply") };
}
static string ResolveBase(string? appName) {
    var name = (appName ?? "").Trim();
    if (name.Equals("glassdoor", StringComparison.OrdinalIgnoreCase) || name.Equals("GlassdoorAutoApply", StringComparison.OrdinalIgnoreCase)) name = "GlassdoorAutoApply";
    else if (name.Equals("linkedin", StringComparison.OrdinalIgnoreCase) || name.Equals("LinkedInAutoApply", StringComparison.OrdinalIgnoreCase)) name = "LinkedInAutoApply";
    else name = "IndeedAutoApply";
    foreach (var candidate in new[] {
        Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "..", name)),
        Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), name)),
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..","..","..","..", name)) })
        if (Directory.Exists(candidate)) return candidate;
    return Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "..", name));
}
static string ResolveLogPath(string? appName) {
    var baseDir = ResolveBase(appName);
    var configPath = Path.Combine(baseDir, "config.json");
    if (File.Exists(configPath)) {
        try { using var doc = JsonDocument.Parse(File.ReadAllText(configPath));
            if (doc.RootElement.TryGetProperty("logPath", out var lp)) { var v = lp.GetString(); if (!string.IsNullOrWhiteSpace(v)) return Path.GetFullPath(Path.IsPathRooted(v) ? v : Path.Combine(baseDir, v)); } } catch { }
    }
    return Path.Combine(baseDir, "applied_jobs.csv");
}
static List<Dictionary<string,string>> ReadCsv(string path) {
    if (!File.Exists(path)) return new();
    var lines = File.ReadAllLines(path);
    if (lines.Length == 0) return new();
    var headers = ParseCsvLine(lines[0]); var list = new List<Dictionary<string,string>>();
    foreach (var line in lines.Skip(1)) { if (string.IsNullOrWhiteSpace(line)) continue; var cols = ParseCsvLine(line); var row = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase); for(int i=0;i<headers.Count;i++) row[headers[i]] = i<cols.Count?cols[i]:""; list.Add(row); }
    return list;
}
static List<string> ParseCsvLine(string line) {
    var res = new List<string>(); var sb = new StringBuilder(); bool q = false;
    for (int i=0;i<line.Length;i++){ var c=line[i]; if(q){ if(c=='"' && i+1<line.Length && line[i+1]=='"'){sb.Append('"'); i++;} else if(c=='"') q=false; else sb.Append(c);} else { if(c==','){res.Add(sb.ToString()); sb.Clear();} else if(c=='"') q=true; else sb.Append(c);} }
    res.Add(sb.ToString()); return res;
}

static string Layout(HttpContext ctx, UserStore store, string title, string active, string body, string? message = null) {
    var name = Enc(ctx.User.FindFirst("displayName")?.Value ?? ctx.User.Identity?.Name ?? "User");
    var role = Enc(ctx.User.FindFirst(ClaimTypes.Role)?.Value ?? "User");
    var me = store.GetUser(ctx.User.Identity?.Name ?? "");
    var gEmail = Enc(me?.GoogleEmail ?? "");
    var isAdmin = ctx.User.IsInRole("Admin");
    string Nav(string key, string href, string label) => $"<a class='nav-link {(active==key?"active":"")}' href='{href}'>{Enc(label)}</a>";
    var nav = Nav("dashboard","/","Dashboard") + Nav("apps","/applications","Applications") + Nav("reports","/reports","Reports & Analytics") + Nav("localrun","/local-run","Local Run Setup") + (isAdmin ? Nav("users","/users","User Management") : "") + Nav("profile","/profile","My Profile");
    var msgHtml = string.IsNullOrWhiteSpace(message) ? "" : $"<div class='alert'>{Enc(message)}</div>";
    var initial = Enc((name.Length>0?name.Substring(0,1):"U").ToUpper());
    var gline = string.IsNullOrWhiteSpace(gEmail) ? "" : $"<div class='small' style='color:#94a3b8;margin-top:4px'>{gEmail}</div>";
    return $@"<!doctype html>
<html lang='en'><head><meta charset='utf-8'/><meta name='viewport' content='width=device-width, initial-scale=1'/>
<title>{Enc(title)} - JobApply Portal</title>
<style>
:root{{--bg:#f4f7fb;--card:#fff;--text:#1f2937;--muted:#6b7280;--line:#e5e7eb;--brand:#1d4ed8;--sidebar:#0f172a}}
*{{box-sizing:border-box}} body{{margin:0;font-family:'Segoe UI',Arial,sans-serif;background:var(--bg);color:var(--text)}} a{{color:var(--brand);text-decoration:none}}
.app{{display:flex;min-height:100vh}} .sidebar{{width:260px;background:linear-gradient(180deg,#0f172a,#111827);color:#e5e7eb;padding:24px 16px;position:sticky;top:0;height:100vh}}
.brand{{font-size:22px;font-weight:700;color:#fff}}.brand small{{display:block;color:#94a3b8;font-size:12px;font-weight:400;margin-top:6px;line-height:1.4}}
.nav{{margin-top:28px;display:flex;flex-direction:column;gap:6px}}.nav-link{{padding:11px 12px;border-radius:10px;color:#cbd5e1;display:block;font-size:14px}}.nav-link:hover,.nav-link.active{{background:#1e293b;color:#fff}}
.side-foot{{position:absolute;bottom:20px;left:16px;right:16px;font-size:12px;color:#94a3b8;line-height:1.7}}
.main{{flex:1;min-width:0}}.topbar{{background:#fff;border-bottom:1px solid var(--line);padding:18px 28px;display:flex;justify-content:space-between;align-items:center;gap:16px}}
.topbar h1{{margin:0;font-size:24px}}.muted{{color:var(--muted)}}.userbox{{display:flex;align-items:center;gap:12px}}
.pill{{background:#eff6ff;color:#1d4ed8;padding:5px 12px;border-radius:999px;font-size:12px;font-weight:700}}
.avatar{{width:36px;height:36px;border-radius:50%;background:#dbeafe;color:#1d4ed8;display:flex;align-items:center;justify-content:center;font-weight:700}}
.content{{padding:28px}}.card{{background:var(--card);border:1px solid var(--line);border-radius:16px;padding:22px;box-shadow:0 1px 2px rgba(0,0,0,.04);margin-bottom:16px}}
.grid{{display:grid;grid-template-columns:repeat(4,minmax(0,1fr));gap:16px;margin-bottom:18px}}.grid3{{display:grid;grid-template-columns:repeat(3,minmax(0,1fr));gap:16px;margin-bottom:18px}}
.row{{display:grid;grid-template-columns:1fr 1fr;gap:16px}}@media(max-width:1100px){{.grid,.grid3{{grid-template-columns:repeat(2,1fr)}}}}@media(max-width:800px){{.app{{display:block}}.sidebar{{position:relative;width:auto;height:auto}}.side-foot{{position:static;margin-top:20px}}.grid,.grid3,.row{{grid-template-columns:1fr}}.topbar{{flex-direction:column;align-items:flex-start}}.content{{padding:18px}}}}
.stat-label{{font-size:13px;color:var(--muted);margin-bottom:8px}}.stat-value{{font-size:32px;font-weight:700}}.stat-sub{{font-size:12px;color:var(--muted);margin-top:8px;line-height:1.5}}
table{{width:100%;border-collapse:collapse;font-size:14px}}th,td{{padding:10px 8px;border-bottom:1px solid var(--line);text-align:left;vertical-align:top}}th{{font-size:12px;color:var(--muted);text-transform:uppercase;letter-spacing:.04em}}
.badge{{display:inline-block;padding:4px 10px;border-radius:999px;font-size:12px;font-weight:600}}.b-applied{{background:#ecfdf5;color:#047857}}.b-skipped{{background:#f3f4f6;color:#374151}}.b-pending{{background:#fffbeb;color:#b45309}}.b-failed{{background:#fef2f2;color:#dc2626}}.b-reply{{background:#eff6ff;color:#1d4ed8}}.b-interview{{background:#f5f3ff;color:#6d28d9}}.b-success{{background:#ecfdf5;color:#065f46}}.b-noreply{{background:#fff7ed;color:#9a3412}}
.btn{{display:inline-block;padding:10px 14px;border-radius:10px;border:1px solid var(--line);background:#fff;color:var(--text);cursor:pointer;font-size:14px}}.btn-primary{{background:var(--brand);color:#fff;border-color:var(--brand)}}.btn-danger{{color:#dc2626;border-color:#fecaca}}
input,select,textarea{{width:100%;padding:10px 12px;border:1px solid #d1d5db;border-radius:10px;font-size:14px;background:#fff;font-family:inherit}}label{{display:block;font-size:13px;color:var(--muted);margin-bottom:6px;font-weight:500}}
.field{{margin-bottom:14px}}.toolbar{{display:flex;gap:10px;align-items:end;flex-wrap:wrap;margin-bottom:16px}}.toolbar .field{{margin:0;min-width:170px}}
.alert{{background:#eff6ff;border:1px solid #bfdbfe;color:#1e40af;padding:12px 14px;border-radius:10px;margin-bottom:16px}}.warn{{background:#fffbeb;border:1px solid #fde68a;color:#92400e;padding:14px 16px;border-radius:12px;margin-bottom:20px;line-height:1.6}}
.section-title{{margin:0 0 14px 0;font-size:17px;font-weight:700}}.small{{font-size:12px;color:var(--muted)}}.table-wrap{{overflow:auto}}
.spinner{{display:inline-block;width:14px;height:14px;border:2px solid #fcd34d;border-top-color:#b45309;border-radius:50%;animation:spin .8s linear infinite;vertical-align:middle;margin-right:8px}}
@keyframes spin{{to{{transform:rotate(360deg)}}}}
.btn[disabled]{{opacity:.7;cursor:wait}}
</style></head><body>
<div class='app'><aside class='sidebar'><div class='brand'>JobApply Portal<small>Indeed &amp; Glassdoor automation tracker</small></div><nav class='nav'>{nav}</nav><div class='side-foot'>Signed in as<br/><strong style='color:#fff'>{name}</strong><br/>{role}{gline}</div></aside>
<main class='main'><div class='topbar'><div><h1>{Enc(title)}</h1><div class='muted'>Professional job application tracking dashboard</div></div><div class='userbox'><span class='pill'>{role}</span><div class='avatar'>{initial}</div><span class='muted'>{name}</span><form method='post' action='/logout' style='margin:0'><button class='btn' type='submit'>Logout</button></form></div></div>
<div class='content'><div class='warn'><strong>Important:</strong> The Indeed/Glassdoor auto-apply bots must run locally (interactive browser). Render cannot complete Google 2FA/CAPTCHA or the required human review before final Submit. This hosted page is for status/log viewing only. Do not store Google passwords in portal files; use local environment variables when running bots.</div>{msgHtml}{body}</div></main></div>

</body></html>";
}

static string RegisterPage(string? error = null, string? username = null, string? displayName = null, string? googleEmail = null) {
    var err = string.IsNullOrWhiteSpace(error) ? "" : $"<div class='error'>{Enc(error)}</div>";
    var u = Enc(username); var d = Enc(displayName); var g = Enc(googleEmail);
    return $@"<!doctype html><html lang='en'><head><meta charset='utf-8'/><meta name='viewport' content='width=device-width, initial-scale=1'/>
<title>Register - JobApply Portal</title>
<style>
*{{box-sizing:border-box}}body{{margin:0;font-family:Segoe UI,Arial,sans-serif;background:#0f172a;min-height:100vh;display:flex;align-items:center;justify-content:center;color:#111827}}
.card{{background:#fff;border-radius:20px;padding:28px;box-shadow:0 20px 50px rgba(0,0,0,.25);width:min(520px,94vw)}}
h2{{margin:0 0 6px}} .muted{{color:#6b7280;margin:0 0 18px;font-size:14px}}
label{{display:block;font-size:13px;font-weight:600;margin:10px 0 6px}}
input{{width:100%;padding:12px 14px;border:1px solid #d1d5db;border-radius:10px;font-size:14px}}
button{{width:100%;margin-top:18px;padding:12px 14px;border:0;border-radius:10px;background:#1d4ed8;color:#fff;font-size:15px;font-weight:700;cursor:pointer}}
button:hover{{background:#1e40af}} .error{{background:#fef2f2;color:#b91c1c;border:1px solid #fecaca;padding:10px 12px;border-radius:10px;margin-bottom:12px;font-size:14px}}
.small{{margin-top:16px;font-size:12px;color:#6b7280;line-height:1.5}} a{{color:#1d4ed8}}
</style></head><body>
  <div class='card'>
    <h2>Create account</h2>
    <p class='muted'>Register to use JobApply Portal (Indeed / Glassdoor / LinkedIn tracking & local bot launch).</p>
    {err}
    <form method='post' action='/register'>
      <label>Username</label><input name='username' value='{u}' autocomplete='username' required />
      <label>Display name</label><input name='displayName' value='{d}' />
      <label>Google email (used by bots)</label><input name='googleEmail' value='{g}' type='email' autocomplete='email' />
      <label>Password</label><input name='password' type='password' autocomplete='new-password' required />
      <label>Confirm password</label><input name='confirmPassword' type='password' autocomplete='new-password' required />
      <button type='submit'>Register</button>
    </form>
    <div class='small'>Already have an account? <a href='/login'>Sign in</a></div>
  </div></body></html>";
}

static string LoginPage(string? error = null, string? username = null) {
    var err = string.IsNullOrWhiteSpace(error) ? "" : $"<div class='error'>{Enc(error)}</div>";
    var u = Enc(username);
    return $@"<!doctype html><html lang='en'><head><meta charset='utf-8'/><meta name='viewport' content='width=device-width, initial-scale=1'/>
<title>Login - JobApply Portal</title>
<style>
*{{box-sizing:border-box}} body{{margin:0;font-family:'Segoe UI',Arial,sans-serif;background:linear-gradient(135deg,#0f172a 0%,#1e3a8a 100%);min-height:100vh;display:flex;align-items:center;justify-content:center;padding:24px;color:#1f2937}}
.wrap{{width:100%;max-width:460px}}.card{{background:#fff;border-radius:18px;padding:34px;box-shadow:0 20px 50px rgba(0,0,0,.25)}}
.brand{{font-size:28px;font-weight:700;color:#0f172a;margin-bottom:4px}}.sub{{color:#6b7280;margin-bottom:24px;line-height:1.5}}
label{{display:block;font-size:13px;color:#374151;margin-bottom:6px;font-weight:600}} input{{width:100%;padding:12px 14px;border:1px solid #d1d5db;border-radius:10px;font-size:14px;margin-bottom:16px}}
.btn{{width:100%;padding:12px 14px;border:0;border-radius:10px;background:#1d4ed8;color:#fff;font-size:15px;font-weight:600;cursor:pointer}} .btn:hover{{background:#1e40af}}
.error{{background:#fef2f2;border:1px solid #fecaca;color:#b91c1c;padding:10px 12px;border-radius:10px;margin-bottom:16px;font-size:14px}}
.note{{margin-top:18px;padding:12px;border-radius:10px;background:#f8fafc;border:1px solid #e5e7eb;color:#6b7280;font-size:12px;line-height:1.6}} .footer{{color:#cbd5e1;text-align:center;margin-top:18px;font-size:12px}}
</style></head>
<body><div class='wrap'><div class='card'>
  <div class='brand'>JobApply Portal</div>
  <div class='sub'>Sign in to manage Indeed, Glassdoor &amp; LinkedIn applications, track replies, interviews, and outcomes.</div>
  {err}
  <form method='post' action='/login'>
    <label for='username'>Username</label><input id='username' name='username' value='{u}' autocomplete='username' required />
    <label for='password'>Password</label><input id='password' name='password' type='password' autocomplete='current-password' required />
    <label style='display:flex;align-items:center;gap:8px;margin:0 0 16px 0;font-weight:500;color:#374151;font-size:13px'>
      <input type='checkbox' name='rememberMe' value='true' style='width:auto;margin:0' /> Remember me (keep me signed in)
    </label>
    <button class='btn' type='submit'>Sign in</button>
  </form>
  <div class='note'>No account? <a href='/register'>Register here</a>.<br/><strong>Default admin (first run):</strong> admin / Admin@12345. Change it after login.</div>
</div><div class='footer'>Secure portal • Role-based access • Local automation only</div></div></body></html>";
}

static string FmtDateInput(string? s) { if (DateTime.TryParse(s, out var dt)) return dt.ToString("yyyy-MM-dd"); return ""; }
static bool OnDate(string? rowDate, string? filterDate) {
    if (string.IsNullOrWhiteSpace(filterDate)) return true;
    if (DateTime.TryParse(rowDate, out var rd) && DateTime.TryParse(filterDate, out var fd)) return rd.Date == fd.Date;
    return (rowDate ?? "").Contains(filterDate);
}
static bool InRange(string? rowDate, string? from, string? to) {
    if (!DateTime.TryParse(rowDate, out var rd)) return string.IsNullOrWhiteSpace(from) && string.IsNullOrWhiteSpace(to);
    var d = rd.Date;
    if (DateTime.TryParse(from, out var f) && d < f.Date) return false;
    if (DateTime.TryParse(to, out var t) && d > t.Date) return false;
    return true;
}
static Summary ReadSummary(string appName) {
    var log = ResolveLogPath(appName);
    if (!File.Exists(log)) return new Summary(appName, 0,0,0,0,0,0,0,0,0,0,"", log);
    var rows = ReadCsv(log);
    int C(string s) => rows.Count(r => string.Equals(r.GetValueOrDefault("Status",""), s, StringComparison.OrdinalIgnoreCase));
    return new Summary(appName, rows.Count, C("Applied") + C("ReviewPending"), C("Applied"), C("Skipped"), C("ReviewPending"), C("Failed"), C("Replied"), C("Interview"), C("Successful") + C("Offer"), C("NoReply"), rows.LastOrDefault()?.GetValueOrDefault("Date","") ?? "", log);
}
static List<Dictionary<string,string>> GetRecent(string appName, int take) {
    var rows = ReadCsv(ResolveLogPath(appName));
    foreach (var r in rows) r["Source"] = appName.Replace("AutoApply","");
    return rows.TakeLast(take).ToList();
}
static List<Dictionary<string,string>> GetRows(string appName) {
    var rows = ReadCsv(ResolveLogPath(appName));
    foreach (var r in rows) { r["Source"] = appName.Replace("AutoApply",""); r["__App"] = appName; }
    return rows;
}
static string StatusBadge(string? status) {
    var s = (status ?? "").Trim();
    var cls = s.Equals("Applied", StringComparison.OrdinalIgnoreCase) ? "b-applied"
        : s.Equals("ReviewPending", StringComparison.OrdinalIgnoreCase) ? "b-pending"
        : s.Equals("Failed", StringComparison.OrdinalIgnoreCase) ? "b-failed"
        : s.Equals("Replied", StringComparison.OrdinalIgnoreCase) ? "b-reply"
        : s.Equals("Interview", StringComparison.OrdinalIgnoreCase) ? "b-interview"
        : (s.Equals("Successful", StringComparison.OrdinalIgnoreCase) || s.Equals("Offer", StringComparison.OrdinalIgnoreCase)) ? "b-success"
        : s.Equals("NoReply", StringComparison.OrdinalIgnoreCase) ? "b-noreply"
        : s.Equals("Reapply", StringComparison.OrdinalIgnoreCase) ? "b-pending" : "b-skipped";
    return $"<span class='badge {cls}'>{Enc(string.IsNullOrWhiteSpace(s) ? "Unknown" : s)}</span>";
}
static string LinkCell(string? url) {
    if (string.IsNullOrWhiteSpace(url)) return "<span class='muted'>-</span>";
    var safe = Enc(url);
    var shortText = url.Length > 42 ? Enc(url[..42]) + "..." : safe;
    return $"<a href='{safe}' target='_blank' rel='noopener noreferrer'>{shortText}</a>";
}

static string DashboardPage(HttpContext ctx, UserStore store) {
    var indeed = ReadSummary("IndeedAutoApply");
    var glassdoor = ReadSummary("GlassdoorAutoApply");
    var linkedin = ReadSummary("LinkedInAutoApply");
    var totalApplied = indeed.appliedCount + glassdoor.appliedCount + linkedin.appliedCount;
    var totalReplies = indeed.replies + glassdoor.replies + linkedin.replies;
    var totalInterviews = indeed.interviews + glassdoor.interviews + linkedin.interviews;
    var totalSuccess = indeed.successful + glassdoor.successful + linkedin.successful;
    var runMsg = (ctx.Request.Query["msg"].ToString() ?? "").Trim();
    string Stat(string label, string value, string sub, string color="#1d4ed8") => $@"
      <div class='card'><div class='stat-label'>{Enc(label)}</div><div class='stat-value' style='color:{color}'>{Enc(value)}</div><div class='stat-sub'>{Enc(sub)}</div></div>";
    var cards = Stat("Total Applied", totalApplied.ToString(), "Applied + review-pending across Indeed & Glassdoor", "#047857")
      + Stat("Replies Received", totalReplies.ToString(), "Applications that got a reply", "#1d4ed8")
      + Stat("Interviews", totalInterviews.ToString(), "Interview stage applications", "#6d28d9")
      + Stat("Successful / Offers", totalSuccess.ToString(), "Successful outcomes", "#065f46");

    string SourceCard(Summary s, string accent) {
        var pct = s.total == 0 ? 0 : (int)Math.Round((s.appliedCount * 100.0) / s.total);
        var name = s.app.Replace("AutoApply","");
        return $@"<div class='card'>
          <div style='display:flex;justify-content:space-between;align-items:center;margin-bottom:10px'>
            <h3 class='section-title' style='margin:0'>{Enc(name)}</h3>
            <span class='badge' style='background:{accent}22;color:{accent}'>{s.total} tracked</span>
          </div>
          <div style='display:grid;grid-template-columns:repeat(3,1fr);gap:10px;font-size:14px'>
            <div><span class='muted'>Applied</span><div style='font-size:22px;font-weight:700;color:#047857'>{s.appliedCount}</div></div>
            <div><span class='muted'>Replies</span><div style='font-size:22px;font-weight:700;color:#1d4ed8'>{s.replies}</div></div>
            <div><span class='muted'>Interviews</span><div style='font-size:22px;font-weight:700;color:#6d28d9'>{s.interviews}</div></div>
            <div><span class='muted'>Successful</span><div style='font-weight:700;color:#065f46'>{s.successful}</div></div>
            <div><span class='muted'>No Reply</span><div style='font-weight:600;color:#9a3412'>{s.noReply}</div></div>
            <div><span class='muted'>Skipped/Failed</span><div style='font-weight:600'>{s.skipped + s.failed}</div></div>
          </div>
          <div class='stat-sub'>Applied/log rate: {pct}% • Last activity: {Enc(string.IsNullOrWhiteSpace(s.lastActivity)?"No activity yet":s.lastActivity)}</div>
          <div class='stat-sub small' style='margin-top:8px'>Log: {Enc(s.log)}</div>
          <div style='margin-top:12px;display:flex;gap:8px;flex-wrap:wrap'><a class='btn' href='/applications?app={Uri.EscapeDataString(s.app)}'>View applications</a> <a class='btn' href='/reports?app={Uri.EscapeDataString(s.app)}'>Analytics</a></div>
        </div>";
    }

    var recent = GetRecent("IndeedAutoApply", 5).Concat(GetRecent("GlassdoorAutoApply", 5)).OrderByDescending(r => r.GetValueOrDefault("Date","")).Take(8).ToList();
    var recentRows = recent.Count == 0 ? "<tr><td colspan='6' class='muted'>No applications logged yet. Run the local bot to start tracking.</td></tr>" : string.Join("", recent.Select(r => $@"<tr>
            <td>{Enc(r.GetValueOrDefault("Date"))}</td><td>{Enc(r.GetValueOrDefault("Source"))}</td><td>{Enc(r.GetValueOrDefault("Company"))}</td><td>{Enc(r.GetValueOrDefault("RoleTitle"))}</td><td>{StatusBadge(r.GetValueOrDefault("Status"))}</td><td>{LinkCell(r.GetValueOrDefault("JobUrl"))}</td></tr>"));

    var cvPath = ResolveResumePath();
    var cvName = Enc(System.IO.Path.GetFileName(cvPath));
    var cvExists = System.IO.File.Exists(cvPath);
    var cvBlock = $@"<div class='card' style='margin-top:16px'>
  <div style='display:flex;justify-content:space-between;gap:12px;align-items:flex-start;flex-wrap:wrap'>
    <div style='min-width:280px;flex:1'>
      <h3 class='section-title' style='margin:0'>Applied CV / Resume</h3>
      <div class='small'>Upload the PDF resume you want the bots to use for Indeed, Glassdoor and LinkedIn.</div>
      <div class='small' style='margin-top:10px'>Current file: <code>{cvName}</code></div>
      <div class='small'>Resolved path: <code>{Enc(cvPath)}</code></div>
      {(cvExists ? "" : "<div class='alert-warn' style='margin-top:10px'>No resume file found yet. Upload one below.</div>")}
      <div class='small' style='margin-top:10px'><b>Local machine:</b> upload copies resume into IndeedAutoApply/GlassdoorAutoApply/LinkedInAutoApply folders. <b>Render:</b> dashboard can store a snapshot, but the auto-apply browser bots cannot run on Render.</div>
    </div>
    <form method='post' action='/resume/upload' enctype='multipart/form-data' style='display:flex;gap:8px;align-items:end;flex-wrap:wrap'>
      <div class='field' style='min-width:260px'><label>Upload resume (PDF)</label><input type='file' name='resume' accept='.pdf,application/pdf' required /></div>
      <div class='field'><label>&nbsp;</label><button class='btn btn-primary' type='submit'>Upload Resume</button></div>
    </form>
  </div>
</div>";

    var body = $@"
<div class='grid'>{cards}</div>
{cvBlock}
<div class='card' style='margin-top:16px'>
  <h3 class='section-title'>Run Auto-Apply (Local Machine)</h3>
  <div class='small' style='margin-bottom:12px'>Click a button to launch the bot on <b>this local PC</b>. A browser window opens; complete Google sign-in/2FA/CAPTCHA if asked. The bot stops before final Submit for your review. <b>This only works when the dashboard is running locally</b> (not on Render).</div>
  {(IsHostedEnvironment() ? @"<div class='alert-warn' style='margin-bottom:12px'>
    <b>Hosted on Render:</b> Render cannot open a browser on your computer, so auto-apply buttons are disabled here.
    <div style='margin-top:8px'><b>To run auto-apply on your PC (works):</b></div>
    <ol style='margin:8px 0 0 18px'>
      <li>On your Windows PC, open this project folder.</li>
      <li>Double-click <code>start-dashboard.cmd</code> (or run <code>dotnet run --project JobApplyDashboard --urls http://localhost:5080</code>).</li>
      <li>Open <a href='http://localhost:5080/' target='_blank'>http://localhost:5080/</a>, sign in, upload resume, then click Apply on Indeed/Glassdoor/LinkedIn.</li>
    </ol>
    <div class='small' style='margin-top:8px'>You can still upload resume and manage status/logs here on Render. For real browser auto-apply, local PC run is required.</div>
  </div>" : "")}
  <div style='display:flex;gap:16px;flex-wrap:wrap;align-items:flex-end'>
    <form method='post' action='/run/indeed' class='run-form' data-label='Indeed' style='min-width:280px'>
      <button class='btn btn-primary' type='submit' {(IsHostedEnvironment() ? "disabled title='Run dashboard locally to launch bot'" : "")}><span class='btn-label'>Apply on Indeed (Launch Bot)</span></button>
      <div class='run-status small' style='display:none;margin-top:8px;color:#92400e'><span class='spinner'></span><span class='run-status-text'></span></div>
    </form>
    <form method='post' action='/run/glassdoor' class='run-form' data-label='Glassdoor' style='min-width:280px'>
      <button class='btn btn-primary' type='submit' style='background:#0c7a43' {(IsHostedEnvironment() ? "disabled title='Run dashboard locally to launch bot'" : "")}><span class='btn-label'>Apply on Glassdoor (Launch Bot)</span></button>
      <div class='run-status small' style='display:none;margin-top:8px;color:#92400e'><span class='spinner'></span><span class='run-status-text'></span></div>
    </form>
    <form method='post' action='/run/linkedin' class='run-form' data-label='LinkedIn' style='min-width:280px'>
      <button class='btn btn-primary' type='submit' style='background:#0a66c2' {(IsHostedEnvironment() ? "disabled title='Run dashboard locally to launch bot'" : "")}><span class='btn-label'>Apply on LinkedIn (Launch Bot)</span></button>
      <div class='run-status small' style='display:none;margin-top:8px;color:#92400e'><span class='spinner'></span><span class='run-status-text'></span></div>
    </form>
  </div>
  <div class='small' style='margin-top:10px'>Uses your saved Google email from <b>My Profile</b>. Password comes from the local env var / config (or saved local password in Profile). Uploaded resume is copied to Indeed/Glassdoor/LinkedIn bot folders when running locally. Bots stop before final Submit.</div>
</div>
<div class='row' style='margin:16px 0'>{SourceCard(indeed, "#2563eb")}{SourceCard(glassdoor, "#0f766e")}{SourceCard(linkedin, "#0a66c2")}</div>
<div class='card'><div style='display:flex;justify-content:space-between;align-items:center;margin-bottom:10px;gap:12px;flex-wrap:wrap'>
  <h3 class='section-title' style='margin:0'>Recent Activity</h3><div style='display:flex;gap:8px;flex-wrap:wrap'><a class='btn' href='/reports'>Reports &amp; Analytics</a><a class='btn' href='/applications'>All applications</a></div></div>
  <div class='table-wrap'><table><thead><tr><th>Date</th><th>Source</th><th>Company</th><th>Role</th><th>Status</th><th>Job URL</th></tr></thead><tbody>{recentRows}</tbody></table></div></div>
<div class='card' style='margin-top:16px'>
  <h3 class='section-title'>How it works</h3>
  <div class='small'>1. Save your Google email in <b>My Profile</b>. 2. Click an <b>Apply</b> button to launch the local bot. 3. Complete Google 2FA/CAPTCHA in the opened browser if prompted. 4. The bot fills applications but stops before final Submit for your manual review. 5. Refresh dashboard/reports and mark outcomes in <b>Applications</b>.</div>
</div>";
    return Layout(ctx, store, "Dashboard", "dash", body, string.IsNullOrWhiteSpace(runMsg) ? null : runMsg);
}

static string ApplicationsPage(HttpContext ctx, UserStore store, string? appFilter, string? statusFilter) {
    var app = (appFilter ?? "all").Trim();
    var status = (statusFilter ?? "all").Trim();
    var date = (ctx.Request.Query["date"].ToString() ?? "").Trim();
    var msg = (ctx.Request.Query["msg"].ToString() ?? "").Trim();
    var bulk = $@"<form method='post' action='/applications/reapply-skipped' style='margin:10px 0 0;display:flex;gap:8px;align-items:end;flex-wrap:wrap'>
      <input type='hidden' name='return' value='{Enc($"/applications?app={Uri.EscapeDataString(app)}&status={Uri.EscapeDataString(status)}&date={Uri.EscapeDataString(date)}")}'/>
      <div class='field' style='min-width:180px'><label>Bulk action</label><select name='scope'><option value='filtered'>Skipped in current filter</option><option value='all'>All skipped (all sources/dates)</option></select></div>
      <div class='field' style='min-width:180px'><label>Source for bulk</label><select name='app'><option value='{Enc(app)}'>Use current source filter</option><option value='all'>All sources</option><option value='IndeedAutoApply'>Indeed</option><option value='GlassdoorAutoApply'>Glassdoor</option><option value='LinkedInAutoApply'>LinkedIn</option></select></div>
      <div class='field' style='min-width:180px'><label>&nbsp;</label><button class='btn btn-warn' type='submit'>Reapply all skipped</button></div>
    </form>";
    IEnumerable<Dictionary<string,string>> rows = new List<Dictionary<string,string>>();
    if (app.Equals("all", StringComparison.OrdinalIgnoreCase) || app.Equals("IndeedAutoApply", StringComparison.OrdinalIgnoreCase)) rows = rows.Concat(GetRows("IndeedAutoApply"));
    if (app.Equals("all", StringComparison.OrdinalIgnoreCase) || app.Equals("GlassdoorAutoApply", StringComparison.OrdinalIgnoreCase)) rows = rows.Concat(GetRows("GlassdoorAutoApply"));
    if (app.Equals("all", StringComparison.OrdinalIgnoreCase) || app.Equals("LinkedInAutoApply", StringComparison.OrdinalIgnoreCase)) rows = rows.Concat(GetRows("LinkedInAutoApply"));
    if (app.Equals("all", StringComparison.OrdinalIgnoreCase) || app.Equals("LinkedInAutoApply", StringComparison.OrdinalIgnoreCase)) rows = rows.Concat(GetRows("LinkedInAutoApply"));
    if (!status.Equals("all", StringComparison.OrdinalIgnoreCase)) rows = rows.Where(r => string.Equals(r.GetValueOrDefault("Status"), status, StringComparison.OrdinalIgnoreCase));
    if (!string.IsNullOrWhiteSpace(date)) rows = rows.Where(r => OnDate(r.GetValueOrDefault("Date"), date));
    var list = rows.OrderByDescending(r => r.GetValueOrDefault("Date","")).ToList();
    string Opt(string val, string label, string cur) => $"<option value='{Enc(val)}' {(string.Equals(val,cur,StringComparison.OrdinalIgnoreCase)?"selected":"")}>{Enc(label)}</option>";
    var rowsHtml = list.Count == 0 ? "<tr><td colspan='8' class='muted'>No records found.</td></tr>" : string.Join("", list.Select(r => {
        var cur = r.GetValueOrDefault("Status") ?? "";
        string SOpt(string v, string l) => $"<option value='{Enc(v)}' {(string.Equals(cur,v,StringComparison.OrdinalIgnoreCase)?"selected":"")}>{Enc(l)}</option>";
        var form = $@"<form method='post' action='/applications/status' style='display:flex;gap:6px;align-items:center;flex-wrap:wrap'>
            <input type='hidden' name='app' value='{Enc(r.GetValueOrDefault("__App"))}'/>
            <input type='hidden' name='jobUrl' value='{Enc(r.GetValueOrDefault("JobUrl"))}'/>
            <input type='hidden' name='date' value='{Enc(r.GetValueOrDefault("Date"))}'/>
            <input type='hidden' name='return' value='{Enc($"/applications?app={Uri.EscapeDataString(app)}&status={Uri.EscapeDataString(status)}&date={Uri.EscapeDataString(date)}")}'/>
            <select name='newStatus' style='width:auto;min-width:150px'>{SOpt("Reapply","Reapply (next run)")}{SOpt("Applied","Applied")}{SOpt("ReviewPending","Review Pending")}{SOpt("Replied","Replied")}{SOpt("Interview","Interview")}{SOpt("Successful","Successful")}{SOpt("NoReply","No Reply")}{SOpt("Skipped","Skipped")}{SOpt("Failed","Failed")}</select>
            <button class='btn' type='submit'>Save</button>
        </form>";
        return $@"<tr>
        <td>{Enc(r.GetValueOrDefault("Date"))}</td><td>{Enc(r.GetValueOrDefault("Source"))}</td><td>{Enc(r.GetValueOrDefault("Company"))}</td>
        <td>{Enc(r.GetValueOrDefault("RoleTitle"))}</td><td>{StatusBadge(r.GetValueOrDefault("Status"))}</td><td class='small'>{Enc(r.GetValueOrDefault("Notes"))}</td><td>{LinkCell(r.GetValueOrDefault("JobUrl"))}</td><td>{form}</td></tr>";
    }));
    var body = $@"
<div class='card'>
  <form method='get' action='/applications' class='toolbar'>
    <div class='field'><label>Source</label><select name='app'>{Opt("all","All sources", app)}{Opt("IndeedAutoApply","Indeed", app)}{Opt("GlassdoorAutoApply","Glassdoor", app)}{Opt("LinkedInAutoApply","LinkedIn", app)}</select></div>
    <div class='field'><label>Status</label><select name='status'>{Opt("all","All statuses", status)}{Opt("Reapply","Reapply", status)}{Opt("Applied","Applied", status)}{Opt("ReviewPending","Review Pending", status)}{Opt("Replied","Replied", status)}{Opt("Interview","Interview", status)}{Opt("Successful","Successful", status)}{Opt("NoReply","No Reply", status)}{Opt("Skipped","Skipped", status)}{Opt("Failed","Failed", status)}</select></div>
    <div class='field'><label>Date</label><input type='date' name='date' value='{Enc(FmtDateInput(date))}' /></div>
    <div class='field'><label>&nbsp;</label><button class='btn btn-primary' type='submit'>Filter</button></div>
  </form>
  <div class='muted' style='margin-bottom:4px'>Showing {list.Count} record(s). Update outcome status directly (Replied / Interview / Successful / No Reply). Use <b>Reapply (next run)</b> to retry a skipped job.</div>
  {bulk}
  <div class='table-wrap'><table><thead><tr><th>Date</th><th>Source</th><th>Company</th><th>Role</th><th>Status</th><th>Notes</th><th>Job URL</th><th>Update Status</th></tr></thead><tbody>{rowsHtml}</tbody></table></div>
</div>";
    return Layout(ctx, store, "Applications", "apps", body, string.IsNullOrWhiteSpace(msg) ? null : msg);
}

static string ReportsPage(HttpContext ctx, UserStore store) {
    var app = (ctx.Request.Query["app"].ToString() ?? "all").Trim();
    var date = (ctx.Request.Query["date"].ToString() ?? "").Trim();
    var from = (ctx.Request.Query["from"].ToString() ?? "").Trim();
    var to = (ctx.Request.Query["to"].ToString() ?? "").Trim();
    IEnumerable<Dictionary<string,string>> rows = new List<Dictionary<string,string>>();
    if (app.Equals("all", StringComparison.OrdinalIgnoreCase) || app.Equals("IndeedAutoApply", StringComparison.OrdinalIgnoreCase)) rows = rows.Concat(GetRows("IndeedAutoApply"));
    if (app.Equals("all", StringComparison.OrdinalIgnoreCase) || app.Equals("GlassdoorAutoApply", StringComparison.OrdinalIgnoreCase)) rows = rows.Concat(GetRows("GlassdoorAutoApply"));
    if (app.Equals("all", StringComparison.OrdinalIgnoreCase) || app.Equals("LinkedInAutoApply", StringComparison.OrdinalIgnoreCase)) rows = rows.Concat(GetRows("LinkedInAutoApply"));
    if (app.Equals("all", StringComparison.OrdinalIgnoreCase) || app.Equals("LinkedInAutoApply", StringComparison.OrdinalIgnoreCase)) rows = rows.Concat(GetRows("LinkedInAutoApply"));
    var all = rows.ToList();
    var filtered = all.Where(r => OnDate(r.GetValueOrDefault("Date"), date) && InRange(r.GetValueOrDefault("Date"), from, to)).ToList();
    int C(IEnumerable<Dictionary<string,string>> src, string srcName, string status) => src.Count(r => (srcName=="all" || string.Equals(r.GetValueOrDefault("__App"), srcName, StringComparison.OrdinalIgnoreCase)) && string.Equals(r.GetValueOrDefault("Status"), status, StringComparison.OrdinalIgnoreCase));
    int CAny(IEnumerable<Dictionary<string,string>> src, string srcName, params string[] statuses) => src.Count(r => (srcName=="all" || string.Equals(r.GetValueOrDefault("__App"), srcName, StringComparison.OrdinalIgnoreCase)) && statuses.Any(s => string.Equals(r.GetValueOrDefault("Status"), s, StringComparison.OrdinalIgnoreCase)));

    string card(string label, int value, string color) => $"<div class='card'><div class='stat-label'>{Enc(label)}</div><div class='stat-value' style='color:{color}'>{value}</div></div>";
    var totalApplied = CAny(filtered, "all", "Applied", "ReviewPending");
    var indeedApplied = CAny(filtered, "IndeedAutoApply", "Applied", "ReviewPending");
    var gdApplied = CAny(filtered, "GlassdoorAutoApply", "Applied", "ReviewPending");
    var replies = C(filtered, "all", "Replied");
    var interviews = C(filtered, "all", "Interview");
    var success = CAny(filtered, "all", "Successful", "Offer");
    var noReply = C(filtered, "all", "NoReply");
    var skipped = C(filtered, "all", "Skipped");
    var failed = C(filtered, "all", "Failed");

    string Opt(string val, string label, string cur) => $"<option value='{Enc(val)}' {(string.Equals(val,cur,StringComparison.OrdinalIgnoreCase)?"selected":"")}>{Enc(label)}</option>";

    var byDate = filtered
        .GroupBy(r => { DateTime.TryParse(r.GetValueOrDefault("Date"), out var d); return d == default ? (r.GetValueOrDefault("Date") ?? "Unknown") : d.ToString("yyyy-MM-dd"); })
        .OrderByDescending(g => g.Key)
        .Select(g => new {
            Date = g.Key,
            Indeed = g.Count(r => r.GetValueOrDefault("__App")=="IndeedAutoApply" && (r.GetValueOrDefault("Status")=="Applied" || r.GetValueOrDefault("Status")=="ReviewPending")),
            Glassdoor = g.Count(r => r.GetValueOrDefault("__App")=="GlassdoorAutoApply" && (r.GetValueOrDefault("Status")=="Applied" || r.GetValueOrDefault("Status")=="ReviewPending")),
            LinkedIn = g.Count(r => r.GetValueOrDefault("__App")=="LinkedInAutoApply" && (r.GetValueOrDefault("Status")=="Applied" || r.GetValueOrDefault("Status")=="ReviewPending")),
            Replied = g.Count(r => r.GetValueOrDefault("Status")=="Replied"),
            Interview = g.Count(r => r.GetValueOrDefault("Status")=="Interview"),
            Successful = g.Count(r => r.GetValueOrDefault("Status")=="Successful" || r.GetValueOrDefault("Status")=="Offer"),
            NoReply = g.Count(r => r.GetValueOrDefault("Status")=="NoReply"),
            Skipped = g.Count(r => r.GetValueOrDefault("Status")=="Skipped"),
            Failed = g.Count(r => r.GetValueOrDefault("Status")=="Failed"),
            Total = g.Count()
        }).ToList();

    var dateRows = byDate.Count == 0 ? "<tr><td colspan='10' class='muted'>No data for selected filters.</td></tr>" : string.Join("", byDate.Select(d => $@"<tr>
        <td><a href='/reports?date={Enc(d.Date)}&app={Enc(app)}'>{Enc(d.Date)}</a></td>
        <td>{d.Indeed}</td><td>{d.Glassdoor}</td><td><strong>{d.Indeed + d.Glassdoor}</strong></td>
        <td>{d.Replied}</td><td>{d.Interview}</td><td>{d.Successful}</td><td>{d.NoReply}</td><td>{d.Skipped}</td><td>{d.Failed}</td></tr>"));

    var detailRows = filtered.OrderByDescending(r => r.GetValueOrDefault("Date","")).Take(200).ToList();
    var detailHtml = detailRows.Count == 0 ? "<tr><td colspan='6' class='muted'>No records.</td></tr>" : string.Join("", detailRows.Select(r => $@"<tr>
        <td>{Enc(r.GetValueOrDefault("Date"))}</td><td>{Enc(r.GetValueOrDefault("Source"))}</td><td>{Enc(r.GetValueOrDefault("Company"))}</td><td>{Enc(r.GetValueOrDefault("RoleTitle"))}</td><td>{StatusBadge(r.GetValueOrDefault("Status"))}</td><td class='small'>{Enc(r.GetValueOrDefault("Notes"))}</td></tr>"));

    var body = $@"
<div class='card'>
  <h3 class='section-title'>Report Filters</h3>
  <form method='get' action='/reports' class='toolbar'>
    <div class='field'><label>Source</label><select name='app'>{Opt("all","All sources", app)}{Opt("IndeedAutoApply","Indeed", app)}{Opt("GlassdoorAutoApply","Glassdoor", app)}{Opt("LinkedInAutoApply","LinkedIn", app)}</select></div>
    <div class='field'><label>Specific date</label><input type='date' name='date' value='{Enc(FmtDateInput(date))}' /></div>
    <div class='field'><label>From</label><input type='date' name='from' value='{Enc(FmtDateInput(from))}' /></div>
    <div class='field'><label>To</label><input type='date' name='to' value='{Enc(FmtDateInput(to))}' /></div>
    <div class='field'><label>&nbsp;</label><button class='btn btn-primary' type='submit'>Apply</button></div>
  </form>
  <div class='small'>Tip: choose a specific date to see history for that day (how many applied via Indeed/Glassdoor, replies, interviews, successful, no reply, etc.).</div>
</div>
<div class='grid'>
  {card("Total Applied", totalApplied, "#047857")}
  {card("Applied via Indeed", indeedApplied, "#2563eb")}
  {card("Applied via Glassdoor", gdApplied, "#0f766e")}
  {card("Replies Received", replies, "#1d4ed8")}
</div>
<div class='grid'>
  {card("Interviews", interviews, "#6d28d9")}
  {card("Successful / Offers", success, "#065f46")}
  {card("No Reply", noReply, "#9a3412")}
  {card("Skipped / Failed", skipped + failed, "#475569")}
</div>
<div class='card'>
  <h3 class='section-title'>Date-wise Analytics</h3>
  <div class='table-wrap'><table>
    <thead><tr><th>Date</th><th>Indeed</th><th>Glassdoor</th><th>LinkedIn</th><th>Total Applied</th><th>Replies</th><th>Interviews</th><th>Successful</th><th>No Reply</th><th>Skipped</th><th>Failed</th></tr></thead>
    <tbody>{dateRows}</tbody>
  </table></div>
</div>
<div class='card'>
  <h3 class='section-title'>Application Details ({detailRows.Count})</h3>
  <div class='table-wrap'><table>
    <thead><tr><th>Date</th><th>Source</th><th>Company</th><th>Role</th><th>Status</th><th>Notes</th></tr></thead>
    <tbody>{detailHtml}</tbody>
  </table></div>
</div>";
    return Layout(ctx, store, "Reports & Analytics", "reports", body);
}


static string UsersPage(HttpContext ctx, UserStore store, string? msg) {
    var users = store.GetUsers();
    var rows = string.Join("", users.Select(u => {
        var isSelf = string.Equals(u.Username, ctx.User.Identity?.Name, StringComparison.OrdinalIgnoreCase);
        var roleForm = $@"<form method='post' action='/users/role' style='display:inline-flex;gap:6px;align-items:center'>
            <input type='hidden' name='username' value='{Enc(u.Username)}'/>
            <select name='role' style='width:auto;padding:6px 8px'><option value='User' {(u.Role=="User"?"selected":"")}>User</option><option value='Admin' {(u.Role=="Admin"?"selected":"")}>Admin</option></select>
            <button class='btn' type='submit'>Update</button></form>";
        var del = isSelf ? "<span class='muted'>Current user</span>" : $@"<form method='post' action='/users/delete' onsubmit=""return confirm('Delete this user?');""><input type='hidden' name='username' value='{Enc(u.Username)}'/><button class='btn btn-danger' type='submit'>Delete</button></form>";
        return $@"<tr><td>{Enc(u.DisplayName)}</td><td>{Enc(u.Username)}</td><td>{Enc(u.GoogleEmail)}</td><td><span class='badge {(u.Role=="Admin"?"b-pending":"b-skipped")}'>{Enc(u.Role)}</span></td><td>{Enc(u.CreatedAt)}</td><td>{roleForm}</td><td>{del}</td></tr>";
    }));
    var body = $@"
<div class='row'><div class='card'><h3 class='section-title'>Users</h3><div class='table-wrap'><table>
  <thead><tr><th>Name</th><th>Username</th><th>Google Email</th><th>Role</th><th>Created</th><th>Change Role</th><th>Action</th></tr></thead><tbody>{rows}</tbody></table></div></div>
  <div class='card'><h3 class='section-title'>Add User</h3>
  <form method='post' action='/users/create'>
    <div class='field'><label>Display name</label><input name='displayName' required /></div>
    <div class='field'><label>Username</label><input name='username' required /></div>
    <div class='field'><label>Password</label><input name='password' type='password' minlength='6' required /></div>
    <div class='field'><label>Role</label><select name='role'><option value='User'>User</option><option value='Admin'>Admin</option></select></div>
    <button class='btn btn-primary' type='submit'>Create user</button>
  </form>
  <hr style='border:0;border-top:1px solid #e5e7eb;margin:20px 0'/>
  <h3 class='section-title'>Reset Password</h3>
  <form method='post' action='/users/reset-password'>
    <div class='field'><label>Username</label><input name='username' required /></div>
    <div class='field'><label>New password</label><input name='password' type='password' minlength='6' required /></div>
    <button class='btn' type='submit'>Reset password</button>
  </form></div></div>";
    return Layout(ctx, store, "User Management", "users", body, msg);
}

static string LocalRunPage(HttpContext ctx, UserStore store) {
    var hosted = IsHostedEnvironment();
    var body = $@"
<div class='card'>
  <h3 class='section-title'>Run Auto-Apply on Your Local Windows PC</h3>
  <div class='small'>Render hosts this dashboard only. Real browser auto-apply (Indeed/Glassdoor/LinkedIn) must run on your local Windows PC because it needs your desktop browser.</div>
  {(hosted ? "<div class='alert-warn' style='margin-top:12px'><b>You are on hosted Render now.</b> Use these steps, then run the same dashboard locally to launch bots.</div>" : "<div class='notice' style='margin-top:12px'><b>You are running locally.</b> You can use the Apply buttons on Dashboard.</div>")}
</div>
<div class='row' style='margin-top:16px'>
  <div class='card col'>
    <h3 class='section-title'>Steps</h3>
    <ol style='margin:0 0 0 18px;line-height:1.8'>
      <li>Open the project folder on your Windows PC.</li>
      <li>Double-click <code>start-dashboard.cmd</code><br/><span class='small'>or run: <code>dotnet run --project JobApplyDashboard --urls http://localhost:5080</code></span></li>
      <li>Open <a href='http://localhost:5080/' target='_blank'>http://localhost:5080/</a></li>
      <li>Sign in/register, upload resume, set Google email in <b>My Profile</b>.</li>
      <li>Click <b>Apply on Indeed / Glassdoor / LinkedIn</b>.</li>
      <li>If Google asks for 2FA/CAPTCHA, complete it manually in the opened browser. The bot stops before final Submit.</li>
    </ol>
  </div>
  <div class='card col'>
    <h3 class='section-title'>What works where</h3>
    <table><thead><tr><th>Feature</th><th>Render</th><th>Local PC</th></tr></thead><tbody>
      <tr><td>Login / Register / Users</td><td>Yes</td><td>Yes</td></tr>
      <tr><td>Resume upload</td><td>Yes (temporary storage)</td><td>Yes (copied to bot folders)</td></tr>
      <tr><td>Status / logs / reports</td><td>Yes</td><td>Yes</td></tr>
      <tr><td>Open browser + auto-apply bot</td><td><b>No</b></td><td><b>Yes</b></td></tr>
    </tbody></table>
  </div>
</div>";
    return Layout(ctx, store, "Local Run Setup", "localrun", body);
}
static string ProfilePage(HttpContext ctx, UserStore store, string? msg) {
    var user = store.GetUser(ctx.User.Identity?.Name ?? "");
    var name = Enc(user?.DisplayName ?? "");
    var username = Enc(user?.Username ?? "");
    var email = Enc(user?.GoogleEmail ?? "");
    var remembered = user?.RememberGooglePassword == true && !string.IsNullOrWhiteSpace(user.GooglePasswordProtected);
    var rememberChecked = remembered ? "checked" : "";
    var savedPwNote = remembered ? "<div class='small' style='margin-bottom:10px;color:#065f46'>A Google password is saved locally for this profile (protected). Leave the field blank to keep it.</div>" : "<div class='small' style='margin-bottom:10px'>No saved Google password. You can enter one when launching bots or save it here for local use.</div>";
    var body = $@"
<div class='row'>
  <div class='card'>
    <h3 class='section-title'>Profile</h3>
    <form method='post' action='/profile'>
      <div class='field'><label>Username</label><input value='{username}' disabled /></div>
      <div class='field'><label>Display name</label><input name='displayName' value='{name}' required /></div>
      <div class='field'><label>Google account email (used for Indeed/Glassdoor bot login)</label><input name='googleEmail' value='{email}' placeholder='name@gmail.com' /></div>
      <div class='field'><label>Google password (optional, for local bot auto-login)</label><input name='googlePassword' type='password' autocomplete='new-password' placeholder='Leave blank to keep saved password' /></div>
      {savedPwNote}
      <label style='display:flex;align-items:center;gap:8px;margin:0 0 10px 0;font-size:13px'><input type='checkbox' name='rememberGooglePassword' value='true' {rememberChecked} /> Remember Google password on this local PC</label>
      <label style='display:flex;align-items:center;gap:8px;margin:0 0 14px 0;font-size:13px'><input type='checkbox' name='clearGooglePassword' value='true' /> Clear saved Google password</label>
      <div class='small' style='margin-bottom:14px'>Saved password is stored locally (DPAPI protected) in the dashboard user file on this PC only. Do not use on shared/public machines. For Render/cloud, do not save passwords.</div>
      <button class='btn btn-primary' type='submit'>Save profile</button>
    </form>
  </div>
  <div class='card'>
    <h3 class='section-title'>Change Password</h3>
    <form method='post' action='/profile/password'>
      <div class='field'><label>Current password</label><input name='currentPassword' type='password' required /></div>
      <div class='field'><label>New password</label><input name='newPassword' type='password' minlength='6' required /></div>
      <button class='btn' type='submit'>Update password</button>
    </form>
  </div>
</div>";
    return Layout(ctx, store, "My Profile", "profile", body, msg);
}


static string UpdateCsvStatus(string appName, string jobUrl, string date, string newStatus, string updatedBy) {
    var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Applied", "ReviewPending", "Replied", "Interview", "Successful", "NoReply", "Skipped", "Failed", "Reapply" };
    if (!allowed.Contains(newStatus)) return "Invalid status.";
    var path = ResolveLogPath(appName);
    if (!File.Exists(path)) return "Log file not found.";
    var lines = File.ReadAllLines(path).ToList();
    if (lines.Count == 0) return "Log file is empty.";
    var headers = ParseCsvLine(lines[0]);
    int statusIdx = headers.FindIndex(h => string.Equals(h, "Status", StringComparison.OrdinalIgnoreCase));
    int urlIdx = headers.FindIndex(h => string.Equals(h, "JobUrl", StringComparison.OrdinalIgnoreCase));
    int dateIdx = headers.FindIndex(h => string.Equals(h, "Date", StringComparison.OrdinalIgnoreCase));
    int notesIdx = headers.FindIndex(h => string.Equals(h, "Notes", StringComparison.OrdinalIgnoreCase));
    if (statusIdx < 0 || urlIdx < 0) return "CSV format not recognized.";
    bool updated = false;
    for (int i = lines.Count - 1; i >= 1; i--) {
        var cols = ParseCsvLine(lines[i]);
        if (urlIdx >= cols.Count) continue;
        var sameUrl = string.Equals((cols[urlIdx] ?? "").Trim(), (jobUrl ?? "").Trim(), StringComparison.OrdinalIgnoreCase);
        var sameDate = string.IsNullOrWhiteSpace(date) || (dateIdx >= 0 && dateIdx < cols.Count && string.Equals((cols[dateIdx] ?? "").Trim(), date.Trim(), StringComparison.OrdinalIgnoreCase));
        if (sameUrl && sameDate) {
            while (cols.Count < headers.Count) cols.Add("");
            cols[statusIdx] = newStatus;
            if (notesIdx >= 0) {
                var note = cols[notesIdx] ?? "";
                var stamp = $"Status updated to {newStatus} by {updatedBy} on {DateTime.Now:yyyy-MM-dd HH:mm}";
                cols[notesIdx] = string.IsNullOrWhiteSpace(note) ? stamp : (note + " | " + stamp);
            }
            lines[i] = string.Join(",", cols.Select(EscCsv));
            updated = true;
            break;
        }
    }
    if (!updated) return "Application row not found.";
    File.WriteAllLines(path, lines);
    return $"Status updated to {newStatus}.";
}

static string EscCsv(string? value) {
    value ??= "";
    if (value.Contains('"') || value.Contains(',') || value.Contains('\n') || value.Contains('\r'))
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    return value;
}

static string BulkReapplySkipped(string appFilter, string dateFilter, string updatedBy) {
    var apps = new List<string>();
    if (appFilter.Equals("all", StringComparison.OrdinalIgnoreCase)) { apps.Add("IndeedAutoApply"); apps.Add("GlassdoorAutoApply"); apps.Add("LinkedInAutoApply"); }
    else if (appFilter.Equals("IndeedAutoApply", StringComparison.OrdinalIgnoreCase) || appFilter.Equals("GlassdoorAutoApply", StringComparison.OrdinalIgnoreCase) || appFilter.Equals("LinkedInAutoApply", StringComparison.OrdinalIgnoreCase)) apps.Add(appFilter);
    else { apps.Add("IndeedAutoApply"); apps.Add("GlassdoorAutoApply"); apps.Add("LinkedInAutoApply"); }

    int changed = 0; int files = 0;
    foreach (var appName in apps) {
        var path = ResolveLogPath(appName);
        if (!File.Exists(path)) continue;
        var lines = File.ReadAllLines(path).ToList();
        if (lines.Count == 0) continue;
        var headers = ParseCsvLine(lines[0]);
        int statusIdx = headers.FindIndex(h => string.Equals(h, "Status", StringComparison.OrdinalIgnoreCase));
        int dateIdx = headers.FindIndex(h => string.Equals(h, "Date", StringComparison.OrdinalIgnoreCase));
        int notesIdx = headers.FindIndex(h => string.Equals(h, "Notes", StringComparison.OrdinalIgnoreCase));
        if (statusIdx < 0) continue;
        bool fileChanged = false;
        for (int i = 1; i < lines.Count; i++) {
            var cols = ParseCsvLine(lines[i]);
            while (cols.Count < headers.Count) cols.Add("");
            var st = (statusIdx < cols.Count ? cols[statusIdx] : "").Trim();
            if (!st.Equals("Skipped", StringComparison.OrdinalIgnoreCase)) continue;
            if (!string.IsNullOrWhiteSpace(dateFilter)) {
                var rowDate = dateIdx >= 0 && dateIdx < cols.Count ? (cols[dateIdx] ?? "") : "";
                if (!OnDate(rowDate, dateFilter)) continue;
            }
            cols[statusIdx] = "Reapply";
            if (notesIdx >= 0) {
                var note = cols[notesIdx] ?? "";
                var stamp = $"Bulk set to Reapply by {updatedBy} on {DateTime.Now:yyyy-MM-dd HH:mm}";
                cols[notesIdx] = string.IsNullOrWhiteSpace(note) ? stamp : (note + " | " + stamp);
            }
            lines[i] = string.Join(",", cols.Select(EscCsv));
            changed++; fileChanged = true;
        }
        if (fileChanged) { File.WriteAllLines(path, lines); files++; }
    }
    return changed == 0 ? "No skipped rows found to reapply." : $"Marked {changed} skipped row(s) as Reapply (next run) across {files} file(s).";
}
record Summary(string app, int total, int appliedCount, int applied, int skipped, int pending, int failed, int replies, int interviews, int successful, int noReply, string lastActivity, string log);

class UserStore {
    private readonly string[] _paths;
    private readonly object _lock = new();
    public UserStore(params string[] paths) { _paths = paths.Select(Path.GetFullPath).Distinct().ToArray(); }
    public void EnsureSeedAdmin() {
        lock(_lock) {
            var users = Load();
            if (users.Count == 0) {
                users.Add(new AppUser { Username = "admin", DisplayName = "Administrator", Role = "Admin", PasswordHash = HashPassword("Admin@12345"), CreatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), GoogleEmail = "vinod.kanmantha@gmail.com" });
                Save(users);
            }
        }
    }
    public AppUser? Validate(string username, string password) {
        lock(_lock) {
            var user = Load().FirstOrDefault(u => string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase));
            if (user is null) return null;
            return VerifyPassword(password, user.PasswordHash) ? user : null;
        }
    }
    public AppUser? GetUser(string username) { lock(_lock) return Load().FirstOrDefault(u => string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase)); }
    public List<AppUser> GetUsers() { lock(_lock) return Load().OrderBy(u => u.Username).ToList(); }
    public string CreateUser(string username, string displayName, string password, string role, string? googleEmail = null) {
        username = (username ?? "").Trim(); displayName = (displayName ?? "").Trim(); googleEmail = (googleEmail ?? "").Trim();
        if (username.Length < 3) return "Username must be at least 3 characters.";
        if (password.Length < 6) return "Password must be at least 6 characters.";
        role = NormalizeRole(role);
        lock(_lock) {
            var users = Load();
            if (users.Any(u => string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase))) return "Username already exists.";
            users.Add(new AppUser { Username = username, DisplayName = string.IsNullOrWhiteSpace(displayName) ? username : displayName, Role = role, PasswordHash = HashPassword(password), CreatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), GoogleEmail = googleEmail });
            Save(users); return "User created.";
        }
    }
    public string UpdateProfile(string username, string displayName, string googleEmail, string? googlePassword = null, bool rememberGooglePassword = false, bool clearGooglePassword = false) {
        lock(_lock) {
            var users = Load();
            var user = users.FirstOrDefault(u => string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase));
            if (user is null) return "User not found.";
            user.DisplayName = string.IsNullOrWhiteSpace(displayName) ? user.Username : displayName.Trim();
            user.GoogleEmail = (googleEmail ?? "").Trim();
            if (clearGooglePassword) { user.GooglePasswordProtected = ""; user.RememberGooglePassword = false; }
            else if (!string.IsNullOrWhiteSpace(googlePassword)) { user.GooglePasswordProtected = ProtectSecret(googlePassword); user.RememberGooglePassword = rememberGooglePassword; }
            else { user.RememberGooglePassword = rememberGooglePassword && !string.IsNullOrWhiteSpace(user.GooglePasswordProtected); if (!user.RememberGooglePassword) user.GooglePasswordProtected = ""; }
            Save(users); return "Profile updated.";
        }
    }
    public string? GetGooglePassword(string username) {
        lock(_lock) {
            var user = Load().FirstOrDefault(u => string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase));
            if (user is null || !user.RememberGooglePassword || string.IsNullOrWhiteSpace(user.GooglePasswordProtected)) return null;
            return UnprotectSecret(user.GooglePasswordProtected);
        }
    }
    static string ProtectSecret(string value) {
        try { var bytes = System.Security.Cryptography.ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, System.Security.Cryptography.DataProtectionScope.CurrentUser); return Convert.ToBase64String(bytes); }
        catch { return Convert.ToBase64String(Encoding.UTF8.GetBytes(value)); } // fallback (local-only file)
    }
    static string? UnprotectSecret(string protectedValue) {
        try { var bytes = Convert.FromBase64String(protectedValue); var plain = System.Security.Cryptography.ProtectedData.Unprotect(bytes, null, System.Security.Cryptography.DataProtectionScope.CurrentUser); return Encoding.UTF8.GetString(plain); }
        catch { try { return Encoding.UTF8.GetString(Convert.FromBase64String(protectedValue)); } catch { return null; } }
    }
    public string ChangePassword(string username, string currentPassword, string newPassword) {
        if (newPassword.Length < 6) return "New password must be at least 6 characters.";
        lock(_lock) {
            var users = Load();
            var user = users.FirstOrDefault(u => string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase));
            if (user is null) return "User not found.";
            if (!VerifyPassword(currentPassword, user.PasswordHash)) return "Current password is incorrect.";
            user.PasswordHash = HashPassword(newPassword); Save(users); return "Password changed.";
        }
    }
    public string DeleteUser(string username, string currentUser) {
        lock(_lock) {
            var users = Load();
            var user = users.FirstOrDefault(u => string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase));
            if (user is null) return "User not found.";
            if (string.Equals(user.Username, currentUser, StringComparison.OrdinalIgnoreCase)) return "You cannot delete your own account.";
            if (user.Role == "Admin" && users.Count(u => u.Role == "Admin") <= 1) return "Cannot delete the last admin.";
            users.Remove(user); Save(users); return "User deleted.";
        }
    }
    public string SetRole(string username, string role, string currentUser) {
        role = NormalizeRole(role);
        lock(_lock) {
            var users = Load();
            var user = users.FirstOrDefault(u => string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase));
            if (user is null) return "User not found.";
            if (string.Equals(user.Username, currentUser, StringComparison.OrdinalIgnoreCase) && role != "Admin") return "You cannot demote your own admin account.";
            if (user.Role == "Admin" && role != "Admin" && users.Count(u => u.Role == "Admin") <= 1) return "Cannot demote the last admin.";
            user.Role = role; Save(users); return "Role updated.";
        }
    }
    public string ResetPassword(string username, string password) {
        if (password.Length < 6) return "Password must be at least 6 characters.";
        lock(_lock) {
            var users = Load();
            var user = users.FirstOrDefault(u => string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase));
            if (user is null) return "User not found.";
            user.PasswordHash = HashPassword(password); Save(users); return "Password reset.";
        }
    }
    private List<AppUser> Load() {
        foreach (var p in _paths) { if (File.Exists(p)) { try { return JsonSerializer.Deserialize<List<AppUser>>(File.ReadAllText(p)) ?? new(); } catch { } } }
        return new();
    }
    private void Save(List<AppUser> users) {
        var json = JsonSerializer.Serialize(users, new JsonSerializerOptions { WriteIndented = true });
        foreach (var p in _paths) { Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllText(p, json); }
    }
    private static string NormalizeRole(string role) => string.Equals(role, "Admin", StringComparison.OrdinalIgnoreCase) ? "Admin" : "User";
    private static string HashPassword(string password) {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, 100000, HashAlgorithmName.SHA256, 32);
        return $"v1.{Convert.ToBase64String(salt)}.{Convert.ToBase64String(hash)}";
    }
    private static bool VerifyPassword(string password, string stored) {
        try {
            var parts = (stored ?? "").Split('.');
            if (parts.Length != 3 || parts[0] != "v1") return false;
            var salt = Convert.FromBase64String(parts[1]);
            var expected = Convert.FromBase64String(parts[2]);
            var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, 100000, HashAlgorithmName.SHA256, 32);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        } catch { return false; }
    }
}
class AppUser {
    public string Username { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Role { get; set; } = "User";
    public string PasswordHash { get; set; } = "";
    public string CreatedAt { get; set; } = "";
    public string GoogleEmail { get; set; } = "";
    public string GooglePasswordProtected { get; set; } = ""; // local-only obfuscated storage; not plaintext
    public bool RememberGooglePassword { get; set; } = false;
}
