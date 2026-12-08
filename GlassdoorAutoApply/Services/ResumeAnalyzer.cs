using System.Text.RegularExpressions;
using UglyToad.PdfPig;
using GlassdoorAutoApply.Models;

namespace GlassdoorAutoApply.Services;

public sealed class ResumeAnalyzer
{
    // Canonical skills/keywords we look for. Extend this list to tune matching.
    private static readonly string[] KnownSkills =
    [
        "c#", "c#.net", ".net", ".net core", "asp.net", "asp.net mvc", "mvc", "web api", "wcf", "web services",
        "rest", "restful", "soap", "entity framework", "ef", "linq", "ado.net",
        "sql server", "t-sql", "sql", "stored procedures", "ssrs", "ssis", "ssas",
        "javascript", "jquery", "angular", "angularjs", "html", "css", "ajax", "json", "xml",
        "azure", "git", "tfs", "iis", "docker", "kubernetes", "microservices",
        "agile", "scrum", "oop", "design patterns", "unit testing", "tdd",
        "visual studio", "mongodb", "sharepoint", "blazor", "razor", "bootstrap"
    ];

    public ResumeProfile Analyze(string pdfPath)
    {
        if (!File.Exists(pdfPath))
            throw new FileNotFoundException($"Resume PDF not found: {pdfPath}", pdfPath);

        var text = ExtractText(pdfPath);
        var profile = new ResumeProfile { RawText = text };

        profile.Email = ExtractEmail(text) ?? "";
        profile.Phone = ExtractPhone(text) ?? "";
        profile.FullName = ExtractName(text) ?? "";
        profile.Location = ExtractLocation(text) ?? "";
        profile.TotalExperienceYears = ExtractYearsOfExperience(text);
        profile.Skills = ExtractSkills(text);
        profile.JobTitles = ExtractJobTitles(text);
        profile.Education = ExtractEducation(text);
        profile.CurrentTitle = profile.JobTitles.FirstOrDefault() ?? "Software Developer";

        return profile;
    }

    private static string ExtractText(string pdfPath)
    {
        using var document = PdfDocument.Open(pdfPath);
        var pages = document.GetPages().Select(p => p.Text ?? string.Empty);
        var raw = string.Join("\n", pages);
        // Normalize whitespace but keep line breaks for heuristics.
        raw = Regex.Replace(raw, "[\t\r]+", " ");
        raw = Regex.Replace(raw, " +", " ");
        raw = Regex.Replace(raw, "\n{3,}", "\n\n");
        return raw.Trim();
    }

    private static string? ExtractEmail(string text)
    {
        var m = Regex.Match(text, @"[A-Z0-9._%+\-]+@[A-Z0-9.\-]+\.[A-Z]{2,}", RegexOptions.IgnoreCase);
        return m.Success ? m.Value.Trim() : null;
    }

    private static string? ExtractPhone(string text)
    {
        // Indian/mobile formats; keep it permissive.
        var m = Regex.Match(text, @"(?:(?:\+?\d{1,3}[\s\-]?)?(?:\d[\s\-]?){9,12})");
        if (!m.Success) return null;
        var digits = Regex.Replace(m.Value, @"\D", "");
        return digits.Length >= 10 ? m.Value.Trim() : null;
    }

    private static string? ExtractName(string text)
    {
        // Heuristic: first non-empty line near the top that looks like a name (2-5 words, letters/spaces).
        var lines = text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).Take(10).ToList();
        foreach (var line in lines)
        {
            if (line.Contains('@') || Regex.IsMatch(line, @"\d")) continue;
            if (Regex.IsMatch(line, @"^(email|mobile|phone|resume|curriculum|profile|summary|objective)\b", RegexOptions.IgnoreCase)) continue;
            var words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length >= 2 && words.Length <= 6 && line.Length <= 60 && Regex.IsMatch(line, @"^[A-Za-z .]+$"))
                return Regex.Replace(line, @"\s+", " ").Trim();
        }
        return lines.FirstOrDefault();
    }

    private static string? ExtractLocation(string text)
    {
        var m = Regex.Match(text, @"\b(Hyderabad|Bengaluru|Bangalore|Chennai|Pune|Mumbai|Delhi|Noida|Gurgaon|Gurugram|Kolkata|Remote|India)\b[^\n]{0,40}", RegexOptions.IgnoreCase);
        return m.Success ? m.Value.Trim().Trim(',', '.', '-') : null;
    }

    private static decimal ExtractYearsOfExperience(string text)
    {
        // Look for patterns like "12 years of IT experience" or "12+ years"
        var patterns = new[]
        {
            @"(\d{1,2})\s*\+?\s*(?:\+|plus)?\s*years?\s+(?:of\s+)?(?:IT\s+|total\s+|overall\s+|professional\s+)?experience",
            @"experience\s*[:\-]?\s*(\d{1,2})\s*\+?\s*years?",
            @"(\d{1,2})\s*\+?\s*years?\b"
        };
        foreach (var p in patterns)
        {
            var m = Regex.Match(text, p, RegexOptions.IgnoreCase);
            if (m.Success && decimal.TryParse(m.Groups[1].Value, out var years) && years > 0 && years < 50)
                return years;
        }

        // Fallback: compute from earliest year mentioned in work history (rough).
        var yearsFound = Regex.Matches(text, @"\b(19|20)\d{2}\b")
            .Select(m => int.TryParse(m.Value, out var y) ? y : 0)
            .Where(y => y >= 1990 && y <= DateTime.Now.Year)
            .ToList();
        if (yearsFound.Count >= 2)
        {
            var min = yearsFound.Min();
            var max = yearsFound.Max();
            var approx = Math.Clamp(max - min, 0, 40);
            if (approx > 0) return approx;
        }
        return 0;
    }

    private static List<string> ExtractSkills(string text)
    {
        var lower = text.ToLowerInvariant();
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var skill in KnownSkills)
        {
            // Word-boundary-ish match; allow . # + in skill names.
            var pattern = @"(?<![a-z0-9])" + Regex.Escape(skill.ToLowerInvariant()) + @"(?![a-z0-9])";
            if (Regex.IsMatch(lower, pattern, RegexOptions.IgnoreCase))
                found.Add(NormalizeSkill(skill));
        }

        // Also capture "Skills" section tokens (comma/bullet separated) for extra signal.
        var skillsSection = Regex.Match(text, @"(?:Technical\s+Skills|Skills\s*/\s*IT\s+Skills|Skills)\s*[:\n](.+?)(?:\n\s*\n|\n[A-Z][a-z]+\s|\z)",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);
        if (skillsSection.Success)
        {
            var tokens = Regex.Split(skillsSection.Groups[1].Value, @"[,\|\n•\u2022;]+")
                .Select(t => t.Trim().Trim('-', ':'))
                .Where(t => t.Length >= 2 && t.Length <= 40)
                .Where(t => !Regex.IsMatch(t, @"^(languages|databases|frameworks|tools|operating systems|web technologies|architectures|server technologies|other\(s\)|business intelligence|debugging tools|issue trackers|windows development|visual studio ides|architectural patterns|web servers|source control)\b", RegexOptions.IgnoreCase));
            foreach (var t in tokens)
            {
                // keep short tokens that look like skills
                if (Regex.IsMatch(t, @"^[A-Za-z0-9 .#+\-/()]+$") && t.Count(char.IsLetter) >= 2)
                    found.Add(t.Trim());
            }
        }

        return found.OrderBy(s => s).ToList();
    }

    private static string NormalizeSkill(string skill) => skill.ToLowerInvariant() switch
    {
        "c#.net" or "c#" => "C#",
        ".net core" => ".NET Core",
        ".net" => ".NET",
        "asp.net" => "ASP.NET",
        "asp.net mvc" => "ASP.NET MVC",
        "web api" => "Web API",
        "wcf" => "WCF",
        "sql server" => "SQL Server",
        "t-sql" => "T-SQL",
        "ado.net" => "ADO.NET",
        "javascript" => "JavaScript",
        "jquery" => "jQuery",
        "angularjs" => "AngularJS",
        "ef" => "Entity Framework",
        "restful" => "REST",
        "oop" => "OOP",
        "tfs" => "TFS",
        "iis" => "IIS",
        "ssrs" => "SSRS",
        "ssis" => "SSIS",
        "ssas" => "SSAS",
        "tdd" => "TDD",
        _ => CultureInfoTitle(skill)
    };

    private static string CultureInfoTitle(string s) =>
        System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(s.ToLowerInvariant());

    private static List<string> ExtractJobTitles(string text)
    {
        var titles = new List<string>();
        var known = new[]
        {
            "Technical Project Lead", "Project Lead", "Team Lead", "Tech Lead", ".NET Tech Lead",
            "Senior .NET Developer", "Sr.NET Developer", "Sr .NET Developer", ".NET Developer",
            "Software Engineer", "Programmer Analyst"
        };
        foreach (var t in known)
        {
            if (Regex.IsMatch(text, Regex.Escape(t), RegexOptions.IgnoreCase))
                titles.Add(t);
        }
        return titles.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static List<string> ExtractEducation(string text)
    {
        var edu = new List<string>();
        if (Regex.IsMatch(text, @"B\.?\s*Tech|Bachelor", RegexOptions.IgnoreCase))
        {
            var m = Regex.Match(text, @"(Bachelors? of Technology[^\n]{0,80}|B\.?\s*Tech[^\n]{0,80})", RegexOptions.IgnoreCase);
            edu.Add(m.Success ? m.Value.Trim() : "B.Tech");
        }
        if (Regex.IsMatch(text, @"Madras University", RegexOptions.IgnoreCase))
            edu.Add("Madras University");
        return edu.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }
}

