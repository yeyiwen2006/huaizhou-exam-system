using ClosedXML.Excel;
using Exam.Admin.ViewModels;
using Exam.Contracts.Common;
using Exam.Contracts.Submissions;

namespace Exam.Admin.Services;

internal static class AnswerWorkbook
{
    public static void Save(string path, AnswerBackup backup)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".partial";
        try
        {
            using (var stream = new FileStream(temp,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None))
            {
                Write(stream,backup);
                stream.Flush(true);
            }
            File.Move(temp,path,true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    internal static void Write(Stream output, AnswerBackup backup)
    {
        using var book = new XLWorkbook();
        var exam = backup.Exam.Info;
        var ordered = exam.Questions.OrderBy(q => q.Value).ToArray();
        var sheet = book.AddWorksheet("考生答案");
        string[] headers = ["考试名称","姓名","班级","准考证号","学生端编号","备份方式","考试状态","保存时间（北京时间）","试卷版本","答案版本","已答题数"];
        for (var col=0;col<headers.Length;col++) sheet.Cell(1,col+1).Value = headers[col];
        for (var col=0;col<ordered.Length;col++) sheet.Cell(1,headers.Length+col+1).Value = $"第{ordered[col].Value}题";
        int row = 1;
        foreach (var candidate in backup.Students.OrderBy(s => s.Server.Admission))
        {
            var server = candidate.Server;
            var current = candidate.UseDirect ? candidate.Direct?.Progress : null;
            WriteRow(candidate.Answers,candidate.Source,candidate.State,candidate.Saved,current?.PaperVersion ?? candidate.BestServerCopy.PaperVersion,
                current?.AnswerVersion ?? candidate.BestServerCopy.AnswerVersion);
            if (candidate.Conflict && candidate.Direct is { } local)
                WriteRow(local.Progress.Answers,"学生端直传","冲突副本，待核对",local.SavedAt,local.Progress.PaperVersion,local.Progress.AnswerVersion);

            void WriteRow(IReadOnlyDictionary<string,AnswerValue>? answers,string source,string state,DateTimeOffset? saved,
                long paperVersion,long answerVersion)
            {
                row++;
                sheet.Cell(row,1).Value = exam.Name;
                sheet.Cell(row,2).Value = server.Name;
                sheet.Cell(row,3).Value = server.ClassText;
                sheet.Cell(row,4).Value = server.Admission;
                sheet.Cell(row,5).Value = server.DeviceNumber;
                sheet.Cell(row,6).Value = source;
                sheet.Cell(row,7).Value = state;
                sheet.Cell(row,8).Value = saved?.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss") ?? "—";
                if (answers is not { Count: > 0 }) return;
                sheet.Cell(row,9).Value = paperVersion;
                sheet.Cell(row,10).Value = answerVersion;
                sheet.Cell(row,11).Value = answers.Count(a => a.Value.Kind != AnswerKind.Empty);
                for (var i=0;i<ordered.Length;i++)
                {
                    var key = ordered[i].Key;
                    sheet.Cell(row,headers.Length+i+1).Value = !answers.TryGetValue(key,out var answer) ? "未备份" :
                        answer.Kind switch
                        {
                            AnswerKind.Empty => "未作答",
                            AnswerKind.Abstain => "不作答",
                            _ => MonitoringDisplay.SelectedOptions(answer.OptionIds,exam.Options.GetValueOrDefault(key))
                        };
                }
            }
        }
        var table = sheet.Range(1,1,row,headers.Length+ordered.Length);
        table.FirstRow().Style.Fill.BackgroundColor = XLColor.FromHtml("#235487");
        table.FirstRow().Style.Font.FontColor = XLColor.White;
        table.FirstRow().Style.Font.Bold = true;
        table.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        sheet.Row(1).Height = 24;
        sheet.Columns(1,headers.Length).Width = 17;
        sheet.Column(1).Width = 30;
        sheet.Column(7).Width = 23;
        sheet.Column(8).Width = 25;
        if (ordered.Length > 0) sheet.Columns(headers.Length+1,headers.Length+ordered.Length).Width = 13;
        sheet.SheetView.Freeze(1,4);
        if (row > 1) table.SetAutoFilter();
        book.SaveAs(output);
    }
}
