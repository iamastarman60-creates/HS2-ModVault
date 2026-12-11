using System.Text.RegularExpressions;

namespace HS2ModVault.Core.Services;

public static class VersionComparer
{
    private static readonly Regex TokenRegex = new(@"(\d+|[a-zA-Z]+)", RegexOptions.Compiled);

    public static string FormatVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "v?";

        var trimmed = raw.Trim().TrimStart('v', 'V');
        return string.IsNullOrWhiteSpace(trimmed) ? "v?" : $"v{trimmed}";
    }

    public static int Compare(string? a, string? b)
    {
        var na = (a ?? string.Empty).Trim().TrimStart('v', 'V');
        var nb = (b ?? string.Empty).Trim().TrimStart('v', 'V');

        var tokensA = TokenRegex.Matches(na).Select(m => m.Value).ToList();
        var tokensB = TokenRegex.Matches(nb).Select(m => m.Value).ToList();

        int max = Math.Max(tokensA.Count, tokensB.Count);
        for (int i = 0; i < max; i++)
        {
            if (i >= tokensA.Count) return -1;
            if (i >= tokensB.Count) return 1;

            bool isNumA = long.TryParse(tokensA[i], out long numA);
            bool isNumB = long.TryParse(tokensB[i], out long numB);

            if (isNumA && isNumB)
            {
                int cmp = numA.CompareTo(numB);
                if (cmp != 0) return cmp;
            }
            else if (isNumA != isNumB)
            {
                return isNumA ? 1 : -1;
            }
            else
            {
                int cmp = string.Compare(tokensA[i], tokensB[i], StringComparison.OrdinalIgnoreCase);
                if (cmp != 0) return cmp;
            }
        }

        return 0;
    }
}