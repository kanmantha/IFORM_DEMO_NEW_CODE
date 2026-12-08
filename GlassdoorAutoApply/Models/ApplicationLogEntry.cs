namespace GlassdoorAutoApply.Models;

public sealed class ApplicationLogEntry
{
    public DateTime Date { get; set; } = DateTime.Now;
    public string Company { get; set; } = "";
    public string RoleTitle { get; set; } = "";
    public string JobUrl { get; set; } = "";
    public string Status { get; set; } = ""; // Applied / Skipped / ReviewPending / Failed
    public string Notes { get; set; } = "";
}

