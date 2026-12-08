namespace GlassdoorAutoApply.Models;

public sealed class ResumeProfile
{
    public string FullName { get; set; } = "";
    public string Email { get; set; } = "";
    public string Phone { get; set; } = "";
    public string Location { get; set; } = "";
    public string CurrentTitle { get; set; } = "";
    public decimal TotalExperienceYears { get; set; }
    public List<string> Skills { get; set; } = new();
    public List<string> JobTitles { get; set; } = new();
    public List<string> Education { get; set; } = new();
    public string RawText { get; set; } = "";

    public string SummaryForMatching()
    {
        var skills = string.Join(", ", Skills.Take(40));
        var titles = string.Join(", ", JobTitles);
        return $"Name: {FullName}\nTitle: {CurrentTitle}\nExperience: {TotalExperienceYears} years\nSkills: {skills}\nTitles: {titles}\nEducation: {string.Join("; ", Education)}";
    }
}

