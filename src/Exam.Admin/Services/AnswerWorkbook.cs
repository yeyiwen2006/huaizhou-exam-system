using System.Text.Json;
using ClosedXML.Excel;
using Exam.Admin.ViewModels;
using Exam.Contracts.Common;
using Exam.Contracts.Submissions;

namespace Exam.Admin.Services;

internal static class AnswerWorkbook
{
    public static void Save(string path, AnswerBackup backup) => SaveExcel(path, stream => Write(stream,backup));

    internal static void SaveExcel(string path, Action<Stream> write)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".partial";
        try
        {
            using (var stream = new FileStream(temp,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None))
            {
                write(stream);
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
            if (candidate.ServerConflict)
                WriteRow(server.Answers,"服务器同步","冲突副本，待核对",server.SavedAt,server.PaperVersion,server.AnswerVersion);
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
        // Keep the display sheet human-readable. Import the original IDs and signed packets,
        // never re-interpret localized option labels, editable status text or device numbers.
        var data = book.AddWorksheet("答卷副本");
        data.Visibility = XLWorksheetVisibility.VeryHidden;
        data.Cell(1,1).Value = "exam-copy-v1";
        data.Cell(1,2).Value = backup.ServerId;
        data.Cell(1,3).Value = exam.ExamId;
        data.Cell(1,4).Value = exam.PaperVersion.ToString();
        var index = 1;
        foreach (var candidate in backup.Students)
        {
            index++;
            var copy = new WorkbookCopy(candidate.BestServerCopy, candidate.UseDirect ? candidate.Signed : null,
                candidate.Conflict || !candidate.WaitingFinal && candidate.Previous?.ReceiptId is not null);
            var encoded = JsonSerializer.Serialize(copy, Json);
            const int chunk = 24000;
            for (var i = 0; i < encoded.Length; i += chunk)
                data.Cell(index,i / chunk + 1).Value = encoded.Substring(i,Math.Min(chunk, encoded.Length - i));
        }
        book.SaveAs(output);
    }

    private static readonly JsonSerializerOptions Json = JsonDefaults.Create();
    private sealed record WorkbookCopy(CollectionStudent Server, SignedCopy? Packet, bool Conflict);

    internal static IEnumerable<BackupCandidate> Read(string path, AnswerBackup local)
    {
        using var book = new XLWorkbook(path);
        if (!book.TryGetWorksheet("答卷副本", out var data) || data.Cell(1,1).GetString() != "exam-copy-v1")
            throw new InvalidDataException("请使用新版考务端导出的全场答案表，旧表格缺少原始答卷信息。");
        if (data.Cell(1,2).GetString() != local.ServerId || data.Cell(1,3).GetString() != local.Exam.Info.ExamId ||
            data.Cell(1,4).GetString() != local.Exam.Info.PaperVersion.ToString())
            throw new InvalidDataException("所选答案备份与当前考试或试卷版本不符。");
        var known = local.Students.ToDictionary(c => c.Server.ParticipationId);
        foreach (var row in data.RowsUsed().Skip(1))
        {
            var item = JsonSerializer.Deserialize<WorkbookCopy>(string.Concat(row.CellsUsed().Select(c => c.GetString())),Json)
                ?? throw new InvalidDataException("答案备份缺少考生记录。");
            var server = item.Server;
            var candidate = new BackupCandidate(server,null,null);
            if (item.Conflict) { yield return candidate with { ImportConflict = true }; continue; }
            if (item.Packet is { } packet)
            {
                var key = known.GetValueOrDefault(server.ParticipationId)?.Server.PublicKey ?? server.PublicKey;
                var direct = key is null ? null : packet.Verify(key,local.ServerId);
                if (direct?.Progress is not { } p || p.ExamId != local.Exam.Info.ExamId ||
                    p.ParticipationId != server.ParticipationId || p.CandidateId != server.CandidateId ||
                    p.EntryVersion != server.EntryVersion || p.AuthorizationVersion != server.AuthorizationVersion ||
                    p.DeviceId != server.DeviceId)
                {
                    yield return candidate with { ImportConflict = true };
                    continue;
                }
                candidate = new(server,packet,direct);
            }
            yield return candidate;
        }
    }
}
