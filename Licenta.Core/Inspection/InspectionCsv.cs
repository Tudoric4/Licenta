using System.Globalization;
using System.Text;

namespace Licenta.Core.Inspection;

/// <summary>
/// The CSV of the history: RFC 4180 (CRLF, quotes doubled), invariant numbers and dates, and a
/// guard against formula injection: a text that a spreadsheet could take for a formula gets an
/// apostrophe in front, so opening the file never runs anything.
/// </summary>
internal static class InspectionCsv
{
    public static readonly string[] Columns =
    [
        "inspection_id", "created_utc", "project", "source", "file_name", "model_version", "verdict",
        "defect_probability", "threshold", "defect_type", "patchcore_score", "segformer_score",
        "unetpp_score", "defect_pixels", "inference_ms", "user",
    ];

    public static void AppendHeader(StringBuilder builder)
    {
        for (var i = 0; i < Columns.Length; i++)
        {
            if (i > 0)
            {
                builder.Append(',');
            }

            builder.Append(Columns[i]);
        }

        builder.Append("\r\n");
    }

    public static void AppendRow(StringBuilder builder, InspectionHistoryItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        var inv = CultureInfo.InvariantCulture;

        builder.Append(item.InspectionId.ToString(inv)).Append(',');
        builder.Append(DateTime.SpecifyKind(item.CreatedAtUtc, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", inv)).Append(',');
        AppendText(builder, item.ProjectName);
        builder.Append(',');
        builder.Append(item.Source == InspectionSource.Folder ? "folder" : "camera").Append(',');
        AppendText(builder, item.OriginalName);
        builder.Append(',');
        builder.Append(item.ModelVersion.ToString(inv)).Append(',');
        builder.Append(item.IsDefect ? "DEFECT" : "OK").Append(',');
        builder.Append(item.DefectProbability.ToString(inv)).Append(',');
        builder.Append(item.Threshold.ToString(inv)).Append(',');
        AppendText(builder, item.DefectTypeName);
        builder.Append(',');
        builder.Append(item.PatchcoreScore.ToString(inv)).Append(',');
        builder.Append(item.SegformerScore.ToString(inv)).Append(',');
        builder.Append(item.UnetppScore.ToString(inv)).Append(',');
        builder.Append(item.DefectPixels.ToString(inv)).Append(',');
        builder.Append(item.InferenceMs.ToString(inv)).Append(',');
        AppendText(builder, item.Username);
        builder.Append("\r\n");
    }

    /// <summary>One text cell: guarded against formulas, then quoted when it needs to be.</summary>
    public static void AppendText(StringBuilder builder, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return;
        }

        var guard = value[0] is '=' or '+' or '-' or '@' or '\t' or '\r';
        var quote = value.AsSpan().IndexOfAny(",\"\r\n") >= 0;

        if (quote)
        {
            builder.Append('"');
        }

        if (guard)
        {
            builder.Append('\'');
        }

        foreach (var c in value)
        {
            if (c == '"')
            {
                builder.Append('"');
            }

            builder.Append(c);
        }

        if (quote)
        {
            builder.Append('"');
        }
    }

    /// <summary>True for a full path of an ordinary file below an existing folder (no device paths).</summary>
    public static bool IsAcceptableDestination(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 32_000 || path.Contains('\0'))
        {
            return false;
        }

        try
        {
            if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\.\", StringComparison.Ordinal) || path.StartsWith(@"\\?\", StringComparison.Ordinal))
            {
                return false;
            }

            var name = Path.GetFileName(path);
            var folder = Path.GetDirectoryName(path);
            return !string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(folder) && Directory.Exists(folder);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }
}
