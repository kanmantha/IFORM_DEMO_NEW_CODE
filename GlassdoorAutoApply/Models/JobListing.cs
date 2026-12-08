namespace GlassdoorAutoApply.Models;

public sealed class JobListing
{
    public string Title { get; set; } = "";
    public string Company { get; set; } = "";
    public string Location { get; set; } = "";
    public string Url { get; set; } = "";
    public string Description { get; set; } = "";
    public int MatchPercent { get; set; }
    public List<string> MatchedKeywords { get; set; } = new();
    public List<string> MissingKeywords { get; set; } = new();
    public bool IsEasyApply { get; set; }
}

