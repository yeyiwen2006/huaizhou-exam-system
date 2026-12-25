using System.IO;
using System.IO.Compression;
using System.Text.RegularExpressions;
using ClosedXML.Excel;
using Exam.Contracts.Administration;
using Exam.Contracts.Common;

namespace Exam.Admin.Services;

public sealed partial class RosterWorkbookService
{
    private const long MaxWorkbookBytes = 10 * 1024 * 1024;
    private const long MaxExpandedBytes = 50 * 1024 * 1024;
    private const int MaxRows = 10_000;
    public const string NameHeader = "姓名";
    public const string ClassHeader = "班级";
    public const string AdmissionHeader = "准考证号";

    public static void WriteAttendance(Stream output, MonitoringSnapshot snapshot)
    {
        // ClosedXML 把首个单引号当作文本前缀，姓名和试场名中的原字符需另行保留。
        static string ExcelText(string value) => value.StartsWith('\'') ? "'" + value : value;

        using var workbook = new XLWorkbook();
        var sheet = workbook.AddWorksheet("实际参加考试名单");
        string[] headers = ["序号", NameHeader, ClassHeader, AdmissionHeader, "试场", "客户端编号"];
        for (var column = 1; column <= headers.Length; column++)
            sheet.Cell(1, column).Value = headers[column - 1];

        sheet.Column(1).Width = 10;
        sheet.Columns(2, 6).Width = 20;
        sheet.Column(4).Width = 28;
        sheet.Columns(2, 6).Style.NumberFormat.Format = "@";
        var header = sheet.Range(1, 1, 1, headers.Length);
        header.Style.Fill.BackgroundColor = XLColor.FromHtml("#235487");
        header.Style.Font.FontColor = XLColor.White;
        header.Style.Font.Bold = true;
        sheet.Row(1).Height = 23;
        sheet.SheetView.FreezeRows(1);

        // 监控页还显示已退出、待裁决的设备冲突，实际参加考试名单只取 Participants。
        var row = 1;
        foreach (var participant in snapshot.Participants)
        {
            row++;
            sheet.Cell(row, 1).Value = row - 1;
            sheet.Cell(row, 2).Value = ExcelText(participant.Name);
            sheet.Cell(row, 3).Value = ClassNumberText.Normalize(participant.ClassText);
            sheet.Cell(row, 4).Value = participant.AdmissionNo;
            sheet.Cell(row, 5).Value = ExcelText(participant.RoomGroupName);
            sheet.Cell(row, 6).Value = participant.ClientNumber;
            if (row % 2 == 0)
                sheet.Range(row, 1, row, headers.Length).Style.Fill.BackgroundColor = XLColor.FromHtml("#EDF4FB");
        }
        var table = sheet.Range(1, 1, row, headers.Length);
        table.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        table.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        if (row > 1) table.SetAutoFilter();
        workbook.SaveAs(output);
    }

    public void CreateTemplate(string path)
    {
        using var workbook = new XLWorkbook();
        var sheet = workbook.AddWorksheet("名册");
        sheet.Cell(1, 1).Value = NameHeader;
        sheet.Cell(1, 2).Value = ClassHeader;
        sheet.Cell(1, 3).Value = AdmissionHeader;
        sheet.Range(1, 1, 1, 3).Style.Font.Bold = true;
        sheet.Columns(2, 3).Style.NumberFormat.Format = "@";
        sheet.Columns(1, 3).Width = 20;
        sheet.SheetView.FreezeRows(1);
        workbook.SaveAs(path);
    }

    public RosterPreview ReadPreview(string path, IReadOnlyCollection<RosterEntryDraft> existing)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        ValidateWorkbookSize(stream);
        stream.Position = 0;
        using var workbook = new XLWorkbook(stream);
        if (workbook.Worksheets.Count != 1)
            throw new RosterImportException("名册必须只有一个工作表，不能静默忽略其他工作表。");
        var sheet = workbook.Worksheets.FirstOrDefault()
                    ?? throw new RosterImportException("工作簿中没有工作表。");

        ValidateHeaders(sheet);
        stream.Position = 0;
        var numericValues = ReadStoredNumericValues(stream);
        var rows = new List<RosterPreviewRow>();
        var lastRow = sheet.LastRowUsed()?.RowNumber() ?? 1;
        if (lastRow - 1 > MaxRows)
        {
            throw new RosterImportException($"名册超过 {MaxRows} 行，请拆分文件后分别预览。 ");
        }
        var admissionIndex = existing.ToDictionary(row => row.AdmissionNo, StringComparer.Ordinal);
        var earlierRows = new Dictionary<string, RosterPreviewRow>(StringComparer.Ordinal);

        for (var rowNumber = 2; rowNumber <= lastRow; rowNumber++)
        {
            if (sheet.Row(rowNumber).CellsUsed().Any(cell => cell.Address.ColumnNumber > 3))
            {
                rows.Add(new RosterPreviewRow(rowNumber, "", "", "", RosterPreviewState.Error,
                    "只允许姓名、班级、准考证号三列。"));
                continue;
            }
            if (Enumerable.Range(1, 3).Any(column => sheet.Cell(rowNumber, column).HasFormula))
            {
                rows.Add(new RosterPreviewRow(rowNumber, "", "", "", RosterPreviewState.Error,
                    "名册不接受公式，请粘贴为文本值后重试。"));
                continue;
            }
            var name = ReadText(sheet.Cell(rowNumber, 1));
            var cellIssues = new List<string>();
            var classText = ReadIdentityCell(sheet.Cell(rowNumber, 2), ClassHeader, numericValues, cellIssues);
            var admissionNo = ReadIdentityCell(sheet.Cell(rowNumber, 3), AdmissionHeader, numericValues, cellIssues);
            if (cellIssues.Count > 0)
            {
                rows.Add(new RosterPreviewRow(rowNumber, name, classText, admissionNo,
                    RosterPreviewState.Error, string.Join(" " , cellIssues)));
                continue;
            }
            if (name.Length == 0 && classText.Length == 0 && admissionNo.Length == 0)
            {
                continue;
            }

            var issues = ValidateFields(name, classText, admissionNo).ToList();
            if (issues.Count == 0) classText = ClassNumberText.Normalize(classText);
            var state = issues.Count == 0 ? RosterPreviewState.New : RosterPreviewState.Error;
            if (issues.Count == 0 && admissionIndex.TryGetValue(admissionNo, out var prior))
            {
                if (StringComparer.Ordinal.Equals(prior.Name, name) &&
                    StringComparer.Ordinal.Equals(ClassNumberText.Normalize(prior.ClassText), classText))
                {
                    state = RosterPreviewState.Duplicate;
                    issues.Add("该记录已存在，将跳过。 ");
                }
                else
                {
                    state = RosterPreviewState.Conflict;
                    issues.Add("准考证号与已有记录冲突。 ");
                }
            }

            earlierRows.TryGetValue(admissionNo, out var earlier);
            if (issues.Count == 0 && earlier is not null)
            {
                if (StringComparer.Ordinal.Equals(earlier.Name, name) &&
                    StringComparer.Ordinal.Equals(earlier.ClassText, classText))
                {
                    state = RosterPreviewState.Duplicate;
                    issues.Add($"与第 {earlier.RowNumber} 行完全重复，将跳过。 ");
                }
                else
                {
                    state = RosterPreviewState.Conflict;
                    issues.Add($"与第 {earlier.RowNumber} 行使用相同准考证号但信息不同。 ");
                }
            }

            var previewRow = new RosterPreviewRow(
                rowNumber,
                name,
                classText,
                admissionNo,
                state,
                string.Concat(issues).Trim());
            rows.Add(previewRow);
            if (admissionNo.Length > 0)
            {
                earlierRows.TryAdd(admissionNo, previewRow);
            }
        }

        return new RosterPreview(rows);
    }

    public static IReadOnlyList<string> ValidateEntry(string name, string classText, string admissionNo) =>
        ValidateFields(name.Trim(), classText.Trim(), admissionNo.Trim()).ToArray();

    private static void ValidateHeaders(IXLWorksheet sheet)
    {
        if (sheet.Row(1).CellsUsed().Any(cell => cell.HasFormula))
            throw new RosterImportException("表头不接受公式，请使用模板中的固定文本表头。");
        var actual = Enumerable.Range(1, 3)
            .Select(column => ReadText(sheet.Cell(1, column)))
            .ToArray();
        var expected = new[] { NameHeader, ClassHeader, AdmissionHeader };
        if (!actual.SequenceEqual(expected, StringComparer.Ordinal))
        {
            throw new RosterImportException(
                $"表头必须依次为“{NameHeader}、{ClassHeader}、{AdmissionHeader}”，当前为“{string.Join('、', actual)}”。");
        }

        if (sheet.Row(1).CellsUsed().Any(cell => cell.Address.ColumnNumber > 3 && ReadText(cell).Length > 0))
        {
            throw new RosterImportException("名册模板只允许姓名、班级、准考证号三列。");
        }
    }

    private static IEnumerable<string> ValidateFields(string name, string classText, string admissionNo)
    {
        if (name.Length == 0)
        {
            yield return "姓名不能为空。 ";
        }
        else if (name.Length > 120)
        {
            yield return "姓名不能超过120字。 ";
        }
        else if (name.Any(char.IsControl))
        {
            yield return "姓名不能包含换行、制表符等控制字符。 ";
        }

        if (classText.Length == 0)
        {
            yield return "班级不能为空。 ";
        }
        else if (!DigitsOnly().IsMatch(classText))
        {
            yield return "班级只能包含数字，并按文本保存。 ";
        }
        else if (classText.Length > 32)
        {
            yield return "班级不能超过32位数字。 ";
        }

        if (admissionNo.Length == 0)
        {
            yield return "准考证号不能为空。 ";
        }
        else if (!DigitsOnly().IsMatch(admissionNo))
        {
            yield return "准考证号只能包含数字，并按文本保存。 ";
        }
        else if (admissionNo.Length > 64)
        {
            yield return "准考证号不能超过64位数字。 ";
        }
    }

    private static string ReadText(IXLCell cell) => cell.GetString().Trim();

    private static void ValidateWorkbookSize(Stream stream)
    {
        if (stream.Length > MaxWorkbookBytes)
        {
            throw new RosterImportException("Excel 文件超过 10 MB 限额。");
        }

        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        long expanded = 0;
        foreach (var entry in archive.Entries)
        {
            expanded = checked(expanded + entry.Length);
            if (expanded > MaxExpandedBytes || archive.Entries.Count > 1_000)
            {
                throw new RosterImportException("Excel 文件解压规模超过安全限额。");
            }
        }
    }

    [GeneratedRegex("^[0-9]+$", RegexOptions.CultureInvariant)]
    private static partial Regex DigitsOnly();
}

public sealed record RosterEntryDraft(string Name, string ClassText, string AdmissionNo);

public enum RosterPreviewState
{
    New,
    Duplicate,
    Conflict,
    Error
}

public sealed record RosterPreviewRow(
    int RowNumber,
    string Name,
    string ClassText,
    string AdmissionNo,
    RosterPreviewState State,
    string Message)
{
    public string StateText => State switch
    {
        RosterPreviewState.New => "可导入",
        RosterPreviewState.Duplicate => "完全重复",
        RosterPreviewState.Conflict => "冲突",
        _ => "错误"
    };
}

public sealed record RosterPreview(IReadOnlyList<RosterPreviewRow> Rows)
{
    public bool HasErrors => Rows.Any(row => row.State is RosterPreviewState.Error or RosterPreviewState.Conflict);
    public int NewCount => Rows.Count(row => row.State == RosterPreviewState.New);
    public int DuplicateCount => Rows.Count(row => row.State == RosterPreviewState.Duplicate);
}

public sealed class RosterImportException(string message) : Exception(message);
