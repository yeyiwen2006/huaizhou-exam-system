using System.Text.Json;
using ClosedXML.Excel;
using Exam.Contracts.Common;
using Exam.Contracts.Importing;
using Exam.Contracts.Submissions;
using Exam.Domain.Reporting;
using Exam.Domain.Scoring;
using Exam.Infrastructure.Packaging;
using Exam.Infrastructure.Reporting;

namespace Exam.Admin.Services;

internal sealed record TemporaryRow(string CandidateId, string Admission, string Name, string ClassText,
    string? Total, Dictionary<string,string> Subjects, string Note);

internal sealed record TemporaryResult(string ExamId, long GradingVersion, TemporaryRow[] Rows,
    string? Comparison = null, long ComparedVersion = 0)
{
    public string Summary => $"已导出临时成绩 {Rows.Count(r => r.Total is not null)} 人，待核对 {Rows.Count(r => r.Total is null)} 人。";

    public TemporaryResult Compare(long version, IReadOnlyList<StudentTotalRow> official)
    {
        var actual = official.ToDictionary(r => r.Participant.CandidateId);
        var details = new List<string>();
        var matched = 0;
        foreach (var row in Rows)
        {
            if (!actual.Remove(row.CandidateId,out var other))
                details.Add($"{row.Admission} {row.Name}　正式成绩中未找到该考生");
            else if (row.Total is null)
                details.Add($"{row.Admission} {row.Name}　{row.Note}，正式总分 {other.TotalScore}");
            else if (ReportJson.Parse(row.Total) != other.TotalScore)
                details.Add($"{row.Admission} {row.Name}　临时总分 {row.Total}，正式总分 {other.TotalScore}");
            else if (other.Subjects.Count != row.Subjects.Count || other.Subjects.Any(s =>
                !row.Subjects.TryGetValue(s.SubjectId, out var score) || ReportJson.Parse(score) != s.Score))
                details.Add($"{row.Admission} {row.Name}　总分相同，科目成绩不同");
            else matched++;
        }
        foreach (var other in actual.Values)
            details.Add($"{other.Participant.ExamNumber} {other.Participant.DisplayName}　仅有正式成绩");
        var rules = version == GradingVersion ? "" : $"　计分规则已从版本 {GradingVersion} 更新到 {version}";
        var summary = $"已核对最近一次临时成绩　一致 {matched} 人　待核对 {details.Count} 人{rules}";
        return this with { Comparison = string.Join(Environment.NewLine, details.Prepend(summary)), ComparedVersion = version };
    }
}

internal static class TemporaryScores
{
    internal static TemporaryResult Export(AnswerBackup local, string rulesPath, string[] workbooks, string target,
        Func<bool> stillAvailable)
    {
        var exam = local.Exam.Info;
        using var input = File.OpenRead(rulesPath);
        var file = JsonSerializer.Deserialize<OfflineGradingFile>(input, JsonDefaults.Create());
        if (file?.Material is not { } material || file.ServerId != local.ServerId || material.ExamId != exam.ExamId ||
            material.PaperVersion != exam.PaperVersion || material.GradingVersion != exam.GradingVersion ||
            material.RuleSetId != exam.RuleSetId || string.IsNullOrEmpty(exam.RuleSetId))
            throw new InvalidDataException($"请选择本场考试的计分文件（试卷版本 {exam.PaperVersion}，规则版本 {exam.GradingVersion}）。");

        var rules = ImportedGradingRules.Create(material.ManifestJson,material.AnswerKeyJson);
        if (rules.ExamId != exam.ExamId || rules.Questions.Count != exam.Questions.Count ||
            rules.Questions.Any(q => exam.Questions.GetValueOrDefault(q.QuestionId) != q.QuestionNo ||
                !exam.Options.TryGetValue(q.QuestionId,out var options) || !options.SequenceEqual(q.OptionIds)))
            throw new InvalidDataException("计分文件中的题目与本场试卷不一致。");
        var manifest = JsonSerializer.Deserialize<ExamManifest>(material.ManifestJson,ImportJson.Create())!;
        var copies = workbooks.Distinct(StringComparer.OrdinalIgnoreCase).SelectMany(path => AnswerWorkbook.Read(path,local));
        var rows = local.Students.Concat(copies).GroupBy(c => c.Server.CandidateId)
            .Select(group => Calculate(exam, rules, group.ToArray())).OrderBy(r => r.Admission).ToArray();
        var result = new TemporaryResult(exam.ExamId,exam.GradingVersion,rows);
        AnswerWorkbook.SaveExcel(target, stream =>
        {
            Write(stream,exam,manifest.Subjects,result);
            if (!stillAvailable()) throw new InvalidDataException("考试状态或计分规则已变化，请重新查看本场考试。");
        });
        return result;
    }

    private static TemporaryRow Calculate(CollectionExam exam, ImportedGradingRules rules, BackupCandidate[] copies)
    {
        var person = copies[0].Server;
        TemporaryRow Pending(string reason) => new(person.CandidateId,person.Admission,person.Name,person.ClassText,null,[],reason);
        if (copies.Any(c => c.Conflict || c.Server.ParticipationId != person.ParticipationId ||
            c.Server.Admission != person.Admission || c.Server.DeviceId != person.DeviceId ||
            c.Server.AuthorizationVersion != person.AuthorizationVersion || c.Server.EntryVersion != person.EntryVersion))
            return Pending("答卷或设备记录冲突");
        var final = copies.FirstOrDefault(c => c.Server.ReceiptId is not null) ?? copies.FirstOrDefault(c => c.WaitingFinal);
        if (final?.Answers is not { Count: > 0 } answers)
            return Pending(copies.Any(c => c.HasAnswers) ? "未收到最终答卷" : "未备份");
        var version = Version(final);
        if (copies.Any(c => c.HasAnswers && (Version(c) > version ||
            (c.WaitingFinal || c.BestServerCopy.ReceiptId is not null || Version(c) == version) &&
            !PersistedProgress.SameAnswerContent(answers,c.Answers!))))
            return Pending("答卷版本或答案冲突");
        var paper = final.UseDirect ? final.Direct!.Progress.PaperVersion : final.Server.PaperVersion;
        if (paper < 1 || paper > exam.PaperVersion || AnswerSheetContract.Validate(rules.Structure,answers) is not null)
            return Pending("试卷版本或答卷内容异常");
        var id = final.Server.ReceiptId ?? final.Direct!.SubmissionId!;
        var outcome = ScoreCalculator.Grade(rules.Questions,answers,new(id,exam.ExamId,person.CandidateId,exam.GradingVersion));
        if (outcome.Grade is not { } grade) return Pending("无法按本场规则计分");
        return new(person.CandidateId,person.Admission,person.Name,person.ClassText,grade.ExactTotalScore,
            grade.Subjects.ToDictionary(s => s.SubjectId,s => s.ExactFinalScore),final.State);

        static long Version(BackupCandidate c) => c.UseDirect ? c.Direct!.Progress.AnswerVersion : c.BestServerCopy.AnswerVersion;
    }

    private static void Write(Stream output, CollectionExam exam, IReadOnlyList<ManifestSubject> subjects, TemporaryResult result)
    {
        using var book = new XLWorkbook();
        WriteSheet("临时成绩",true);
        WriteSheet("待核对",false);
        book.SaveAs(output);

        void WriteSheet(string name, bool scored)
        {
            var sheet = book.AddWorksheet(name);
            string[] headers = scored ? ["准考证号","姓名","班级","临时总分",..subjects.Select(s => s.Name),"答卷状态"] :
                ["准考证号","姓名","班级","待核对原因"];
            var width = headers.Length;
            sheet.Range(1,1,1,width).Merge().FirstCell().Value =
                $"{exam.Name}　{name}　试卷版本 {exam.PaperVersion}　规则版本 {exam.GradingVersion}";
            sheet.Range(2,1,2,width).Merge().FirstCell().Value = result.Summary + "以服务器正式成绩为准。";
            sheet.Columns(1,width).Width = 18;
            sheet.Column(width).Width = scored ? 24 : 36;
            for (var i = 0; i < width; i++) sheet.Cell(3,i+1).Value = headers[i];
            var row = 3;
            foreach (var item in result.Rows.Where(r => (r.Total is not null) == scored))
            {
                row++;
                sheet.Cell(row,1).Value = item.Admission;
                sheet.Cell(row,2).Value = item.Name;
                sheet.Cell(row,3).Value = item.ClassText;
                if (item.Total is not null)
                {
                    ReportWorkbookWriter.Score(sheet.Cell(row,4),ReportJson.Parse(item.Total));
                    for (var i = 0; i < subjects.Count; i++)
                        ReportWorkbookWriter.Score(sheet.Cell(row,5+i),ReportJson.Parse(item.Subjects[subjects[i].SubjectId]));
                }
                sheet.Cell(row,width).Value = item.Note;
                if (row % 2 != 0) sheet.Range(row,1,row,width).Style.Fill.BackgroundColor = XLColor.FromHtml("#f1f5fa");
            }
            var title = sheet.Range(1,1,1,width);
            title.Style.Font.Bold = true;
            title.Style.Font.FontSize = 14;
            title.Style.Font.FontColor = XLColor.White;
            title.Style.Fill.BackgroundColor = XLColor.FromHtml("#235487");
            sheet.Range(2,1,2,width).Style.Font.FontColor = XLColor.FromHtml("#9c4800");
            sheet.Range(3,1,3,width).Style.Fill.BackgroundColor = XLColor.FromHtml("#dfebfb");
            sheet.Range(3,1,3,width).Style.Font.Bold = true;
            sheet.Range(1,1,row,width).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            sheet.Range(1,1,row,width).Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
            sheet.Rows(1,row).Height = 23;
            sheet.Row(1).Height = 32;
            if (row > 3) sheet.Range(3,1,row,width).SetAutoFilter();
            sheet.SheetView.Freeze(3,2);
        }
    }
}
