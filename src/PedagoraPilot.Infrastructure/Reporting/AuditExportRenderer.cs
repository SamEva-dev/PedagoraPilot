using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using PedagoraPilot.Application.Common.Errors;
using PedagoraPilot.Contracts.Reporting;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace PedagoraPilot.Infrastructure.Reporting;

public static class AuditExportRenderer
{
    private const int MaxDetailRows = 20000;
    private const int MaxPdfDetailRows = 3000;
    public static ReportExportDto Render(PagedAuditDto data, string format, string language, bool changesOnly,
        IConfiguration configuration, CancellationToken ct)
    {
        using var translations = Load(language);
        string L(string key, string fallback = "ui.unknown") => Translate(translations.RootElement, key) ?? Translate(translations.RootElement, fallback) ?? "—";
        var now = DateTimeOffset.UtcNow;
        var culture = CultureInfo.GetCultureInfo(language == "fr" ? "fr-FR" : "en-GB");
        string Date(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
        string Value(string field, string? value)
        {
            if (string.IsNullOrEmpty(value)) return "—";
            if (field.EndsWith("Minutes", StringComparison.Ordinal) && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes)) return minutes.ToString("N0", culture) + " min";
            if (field.EndsWith("Percent", StringComparison.Ordinal) && decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var percent)) return percent.ToString(culture) + " %";
            if (field.EndsWith("Date", StringComparison.Ordinal) && DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)) return day.ToString("d", culture);
            if ((field.EndsWith("arrival", StringComparison.Ordinal) || field.EndsWith("departure", StringComparison.Ordinal)) && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)) return Date(time);
            if (field.EndsWith("status", StringComparison.Ordinal) || field.EndsWith("level", StringComparison.Ordinal) || field.EndsWith("decision", StringComparison.Ordinal) || field.EndsWith("outcome", StringComparison.Ordinal) || field.EndsWith("attendance", StringComparison.Ordinal) || value is "True" or "False") return L("values." + value, "ui.unknownValue");
            return value;
        }
        var headings = new[] {"date","author","roles","category","action","target","field","before","after","reason"}.Select(k => L("ui." + k)).ToArray();
        var rows = new List<string[]>();
        foreach (var item in data.Items)
        {
            ct.ThrowIfCancellationRequested();
            var actor = string.IsNullOrWhiteSpace(item.UserDisplayName) || Guid.TryParse(item.UserDisplayName, out _) ? L("ui.unknownAuthor") : item.UserDisplayName!;
            if (item.ActorNameResolvedFromDirectory) actor += " (" + L("ui.exportCurrentName") + ")";
            var roles = string.Join(", ", item.ActorRoles.Select(r => L("roles." + r.Split('.').Last().Replace("_", "").ToLowerInvariant(), "ui.unknownRole")));
            var actionKey = item.ActionKey.StartsWith("audit.", StringComparison.Ordinal) ? item.ActionKey[6..] : "actions.other";
            var prefix = new[] {Date(item.OccurredAtUtc),actor,roles,L("categories."+item.Category,"categories.other"),L(actionKey,"actions.other"),item.EntityLabel ?? L("ui.unknownTarget")};
            if (item.Changes.Count == 0) rows.Add([..prefix,"—","—","—",item.Reason ?? "—"]);
            else
            {
                var subjects = item.Changes.Select(c=>c.SubjectId).Distinct().ToArray();
                foreach (var change in item.Changes)
                {
                var subject = change.SubjectLabel;
                if (string.IsNullOrWhiteSpace(subject) && subjects.Length > 1)
                    subject = $"{L("ui.subject")} {Array.IndexOf(subjects, change.SubjectId)+1}";
                rows.Add([..prefix,string.Join(" — ", new[]{subject, L("fields."+change.Field)}.Where(s=>!string.IsNullOrWhiteSpace(s))),Value(change.Field,change.Before),Value(change.Field,change.After),item.Reason ?? "—"]);
                if (rows.Count > (format == "pdf" ? MaxPdfDetailRows : MaxDetailRows)) throw new ValidationApplicationException(ErrorKeys.AuditExportLimit);
                }
            }
            if (rows.Count > (format == "pdf" ? MaxPdfDetailRows : MaxDetailRows)) throw new ValidationApplicationException(ErrorKeys.AuditExportLimit);
        }
        var organization = data.OrganizationName ?? L("ui.unknownTarget");
        var name = $"audit-{(changesOnly ? "changes" : "activity")}-{now:yyyyMMdd-HHmmss}.{format}";
        if (format == "csv")
        {
            var text = new StringBuilder("\uFEFF");
            text.AppendJoin(';', new[]{L("ui.exportOrganization")}.Concat(headings).Select(CsvCell)).Append("\r\n");
            foreach (var row in rows) { ct.ThrowIfCancellationRequested(); text.AppendJoin(';', new[]{organization}.Concat(row).Select(CsvCell)).Append("\r\n"); }
            return new(name,"text/csv; charset=utf-8",Encoding.UTF8.GetBytes(text.ToString()));
        }
        if (format != "pdf") throw new ValidationApplicationException(ErrorKeys.ValidationFailed);
        if (!Enum.TryParse<LicenseType>(configuration["Signatures:Pdf:QuestPdfLicense"], true, out var license) || !Enum.IsDefined(license))
            throw new InvalidOperationException("Configure an approved QuestPDF license before exporting audit PDF.");
        QuestPDF.Settings.License = license;
        var bytes = Document.Create(document => document.Page(page =>
        {
            page.Size(PageSizes.A4.Landscape()); page.Margin(24); page.DefaultTextStyle(t=>t.FontSize(8));
            page.Header().Column(col=>{
                col.Item().Text("PEDAGORAPILOT — " + L(changesOnly ? "ui.changesTitle" : "ui.activityTitle")).Bold().FontSize(15);
                col.Item().PaddingTop(4).Text($"{L("ui.exportOrganization")}: {organization}").SemiBold();
                col.Item().PaddingTop(4).Text($"{L("ui.exportGenerated")}: {Date(now)}   |   {L("ui.exportCount")}: {data.Total}   |   {L("ui.exportUtc")}");
                col.Item().PaddingBottom(8).Text(L("ui.exportConfidential")).Italic();
            });
            page.Content().PaddingTop(6).Column(col=>{
                if (rows.Count == 0) col.Item().Text(L("ui.empty"));
                else col.Item().Table(table=>{
                    table.ColumnsDefinition(c=>{foreach(var weight in new[]{1.35f,1.1f,0.9f,0.9f,1.35f,1.25f,1.25f,1f,1f,1.5f}) c.RelativeColumn(weight);});
                    table.Header(header=>{foreach(var h in headings) header.Cell().Background(Colors.BlueGrey.Darken3).Padding(4).Text(h).FontColor(Colors.White).Bold();});
                    foreach(var row in rows){ct.ThrowIfCancellationRequested(); foreach(var cell in row) table.Cell().BorderBottom(0.5f).BorderColor(Colors.Grey.Lighten2).Padding(4).Text(cell);}
                });
            });
            page.Footer().AlignCenter().Text(t=>{t.Span("PedagoraPilot — ");t.CurrentPageNumber();t.Span(" / ");t.TotalPages();});
        })).GeneratePdf();
        ct.ThrowIfCancellationRequested();
        return new(name,"application/pdf",bytes);
    }

    public static string CsvCell(string value)
    {
        // Strip no content: quote and prefix dangerous spreadsheet formulas, including control whitespace.
        var probe = value.TrimStart();
        while (probe.Length > 0 && (char.IsControl(probe[0]) || probe[0] == '\uFEFF')) probe = probe[1..].TrimStart();
        if (value.StartsWith('\t') || value.StartsWith('\r') || value.StartsWith('\n') || (probe.Length > 0 && "=+-@＝＋－＠".Contains(probe[0]))) value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }
    private static JsonDocument Load(string language)
    {
        var assembly = typeof(AuditExportRenderer).Assembly;
        var resource = assembly.GetManifestResourceNames().Single(n=>n.EndsWith($".Reporting.Translations.audit.{language}.json",StringComparison.Ordinal));
        using var stream = assembly.GetManifestResourceStream(resource)!;
        return JsonDocument.Parse(stream);
    }
    private static string? Translate(JsonElement root,string key)
    {
        foreach (var part in key.Split('.'))
        {
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(part, out var next)) return null;
            root = next;
        }
        return root.ValueKind == JsonValueKind.String ? root.GetString() : null;
    }
}
