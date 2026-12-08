using System.Text.RegularExpressions;
using GlassdoorAutoApply.Models;

namespace GlassdoorAutoApply.Services;

public sealed class JobMatcher
{
    // Weights: core tech skills matter most for a 70% threshold.
    private static readonly string[] CoreDotNet = [
        "c#", ".net", "asp.net", "asp.net mvc", "mvc", "web api", "sql server", "entity framework", "linq"
    ];

    public MatchResult Evaluate(ResumeProfile resume, string jobDescription)
    {
        var jd = (jobDescription ?? string.Empty).ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(jd))
            return new MatchResult(100, [".NET/C# (JD text unavailable)"], [], "JD text unavailable; proceeding because this is a .NET search result.");

        // User request: do not skip .NET jobs.
        var isDotNetRole = Regex.IsMatch(jd, @"(\.net|dot\s*net|c#|asp\.net|asp\.net core|vb\.net|entity framework|ef core|blazor|maui|winforms|wpf)", RegexOptions.IgnoreCase);
        if (isDotNetRole)
        {
            var dotnetMatched = new List<string>();
            var dotnetMissing = new List<string>();
            foreach (var kw in CoreDotNet)
            {
                if (!AppearsInJd(jd, kw)) continue;
                if (ResumeHas(resume.Skills.Select(x=>x.ToLowerInvariant()).ToList(), kw)) dotnetMatched.Add(Display(kw)); else dotnetMissing.Add(Display(kw));
            }
            if (dotnetMatched.Count == 0) dotnetMatched.Add(".NET/C#");
            return new MatchResult(100, dotnetMatched.Distinct().ToList(), dotnetMissing.Distinct().ToList(), ".NET role detected - auto-apply enabled (no skip).");
        }

        // Build candidate keyword set: resume skills + core anchors.
        var resumeSkills = resume.Skills.Select(s => s.ToLowerInvariant()).Distinct().ToList();
        var keywords = resumeSkills
            .Concat(CoreDotNet)
            .Distinct()
            .ToList();

        var matched = new List<string>();
        var missing = new List<string>();

        foreach (var kw in keywords)
        {
            bool requiredSignal = AppearsInJd(jd, kw);
            if (!requiredSignal) continue; // only score keywords that are actually mentioned in JD

            if (ResumeHas(resumeSkills, kw))
                matched.Add(Display(kw));
            else
                missing.Add(Display(kw));
        }

        // If JD mentions very few recognizable keywords, fall back to generic .NET role heuristic.
        if (matched.Count + missing.Count < 5)
        {
            return FallbackHeuristic(resume, jd);
        }

        var total = matched.Count + missing.Count;
        var percent = (int)Math.Round((matched.Count * 100.0) / total);

        // Small boost if title clearly matches.
        if (Regex.IsMatch(jd, @"\b(\.net|dot net|c#)\b") && resumeSkills.Contains("c#")) percent = Math.Min(100, percent + 5);
        if (Regex.IsMatch(jd, @"\b(lead|senior|sr\.)\b") && resume.TotalExperienceYears >= 7) percent = Math.Min(100, percent + 3);

        percent = Math.Clamp(percent, 0, 100);
        var reason = $"Matched {matched.Count}/{total} JD-mentioned keywords.";
        return new MatchResult(percent, matched.Distinct().ToList(), missing.Distinct().ToList(), reason);
    }

    private static MatchResult FallbackHeuristic(ResumeProfile resume, string jd)
    {
        var signals = new (string label, bool hit)[]
        {
            (".NET/C#", Regex.IsMatch(jd, @"\b(\.net|dot net|c#|asp\.net)\b")),
            ("SQL/DB", Regex.IsMatch(jd, @"\b(sql|database|sql server)\b")),
            ("Web/API", Regex.IsMatch(jd, @"\b(web api|rest|api|mvc|web)\b")),
            ("Experience", !Regex.IsMatch(jd, @"(\d{1,2})\+?\s*years") || ExtractMinYears(jd) <= (int)(resume.TotalExperienceYears == 0 ? 12 : resume.TotalExperienceYears)),
            ("Role relevance", Regex.IsMatch(jd, @"\b(developer|engineer|lead|programmer|software)\b"))
        };
        var matched = signals.Where(s => s.hit).Select(s => s.label).ToList();
        var missing = signals.Where(s => !s.hit).Select(s => s.label).ToList();
        var percent = (int)Math.Round(matched.Count * 100.0 / signals.Length);
        return new MatchResult(percent, matched, missing, "Fallback heuristic used (JD keyword overlap sparse).");
    }

    private static int ExtractMinYears(string jd)
    {
        var m = Regex.Match(jd, @"(\d{1,2})\+?\s*-\s*(\d{1,2})\s*years|(\d{1,2})\+?\s*years");
        if (!m.Success) return 0;
        var g = m.Groups[3].Success ? m.Groups[3].Value : m.Groups[1].Value;
        return int.TryParse(g, out var y) ? y : 0;
    }

    private static bool AppearsInJd(string jd, string kw)
    {
        var pattern = @"(?<![a-z0-9])" + Regex.Escape(kw) + @"(?![a-z0-9])";
        return Regex.IsMatch(jd, pattern, RegexOptions.IgnoreCase);
    }

    private static bool ResumeHas(List<string> resumeSkills, string kw)
    {
        // Normalize a few aliases.
        if (kw == "asp.net mvc" && (resumeSkills.Contains("mvc") || resumeSkills.Contains("asp.net mvc"))) return true;
        if (kw == "restful" && resumeSkills.Contains("rest")) return true;
        return resumeSkills.Contains(kw);
    }

    private static string Display(string kw) => kw switch
    {
        "c#" => "C#",
        ".net" => ".NET",
        "asp.net" => "ASP.NET",
        "asp.net mvc" => "ASP.NET MVC",
        "web api" => "Web API",
        "sql server" => "SQL Server",
        "t-sql" => "T-SQL",
        "javascript" => "JavaScript",
        "jquery" => "jQuery",
        _ => kw.Length <= 4 ? kw.ToUpperInvariant() : char.ToUpperInvariant(kw[0]) + kw[1..]
    };
}

public sealed record MatchResult(int Percent, List<string> Matched, List<string> Missing, string Reason);

