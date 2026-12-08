using System.Globalization;
using System.Text;
using GlassdoorAutoApply.Models;

namespace GlassdoorAutoApply.Services;

public sealed class CsvLogger
{
    private readonly string _path;
    private readonly object _lock = new();

    public CsvLogger(string path)
    {
        _path = Path.GetFullPath(path);
        EnsureHeader();
    }

    public string PathOnDisk => _path;

    private void EnsureHeader()
    {
        lock (_lock)
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            if (!File.Exists(_path))
            {
                File.WriteAllText(_path, "Date,Company,RoleTitle,JobUrl,Status,Notes" + Environment.NewLine, Encoding.UTF8);
            }
        }
    }

    public IReadOnlySet<string> GetAppliedOrSeenUrls()
    {
        lock (_lock)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!File.Exists(_path)) return set;
            foreach (var line in File.ReadLines(_path).Skip(1))
            {
                var cols = ParseCsvLine(line);
                if (cols.Count >= 5)
                {
                    var status = (cols[4] ?? "").Trim();
                    // "Reapply" means user wants this skipped row retried.
                    if (status.Equals("Reapply", StringComparison.OrdinalIgnoreCase)) continue;
                    var url = NormalizeUrl(cols[3]);
                    if (!string.IsNullOrWhiteSpace(url)) set.Add(url);
                }
            }
            return set;
        }
    }

    public void Append(ApplicationLogEntry entry)
    {
        lock (_lock)
        {
            var line = string.Join(",",
                Esc(entry.Date.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)),
                Esc(entry.Company),
                Esc(entry.RoleTitle),
                Esc(entry.JobUrl),
                Esc(entry.Status),
                Esc(entry.Notes));
            File.AppendAllText(_path, line + Environment.NewLine, Encoding.UTF8);
        }
    }

    public static string NormalizeUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "";
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            var jk = GetQueryParam(uri.Query, "jk") ?? GetQueryParam(uri.Query, "vjk");
            if (!string.IsNullOrWhiteSpace(jk))
                return $"{uri.Scheme}://{uri.Host}{uri.AbsolutePath}?jk={jk}";
            // keep stable path without tracking
            return $"{uri.Scheme}://{uri.Host}{uri.AbsolutePath}".TrimEnd('/');
        }
        return url.Trim();
    }

    private static string? GetQueryParam(string query, string key)
    {
        if (string.IsNullOrEmpty(query)) return null;
        var q = query.TrimStart('?');
        foreach (var part in q.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = part.Split('=', 2);
            if (kv.Length == 2 && kv[0].Equals(key, StringComparison.OrdinalIgnoreCase))
                return Uri.UnescapeDataString(kv[1]);
        }
        return null;
    }

    private static string Esc(string? value)
    {
        value ??= "";
        if (value.Contains('"') || value.Contains(',') || value.Contains('\n') || value.Contains('\r'))
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        return value;
    }

    private static List<string> ParseCsvLine(string line)
    {
        var result = new List<string>();
        if (line == null) return result;
        var sb = new StringBuilder();
        bool inQuotes = false;
        for (int i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (inQuotes)
            {
                if (c == '"' && i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                else if (c == '"') inQuotes = false;
                else sb.Append(c);
            }
            else
            {
                if (c == ',') { result.Add(sb.ToString()); sb.Clear(); }
                else if (c == '"') inQuotes = true;
                else sb.Append(c);
            }
        }
        result.Add(sb.ToString());
        return result;
    }
}

