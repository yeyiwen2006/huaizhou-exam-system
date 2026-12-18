using Exam.Domain.Reporting;

namespace Exam.Admin.Reporting;

// Presentation-only values. The server result owns ranks, row order, and means.
public enum ReportTableKind { StudentTotals, SubjectScores, SubjectAnswers, QuestionScores, ClassAverages }

public sealed record ReportTableColumn(string Header, double Width = 120)
{
    public string DisplayHeader { get; init; } = Header;
}
public sealed record ReportTableCell(string Text, bool IsRed = false);
public sealed record ReportTableRow(IReadOnlyList<ReportTableCell> Cells);
public sealed record ReportTable(
    ReportTableKind Kind,
    string Title,
    string? SubjectId,
    IReadOnlyList<ReportTableColumn> Columns,
    IReadOnlyList<ReportTableRow> Rows,
    IReadOnlyList<string>? MeanFooter);

public static class ReportTableProjection
{
    public static IReadOnlyList<ReportTable> Build(ReportCalculationResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var tables = new List<ReportTable> { StudentTotals(result) };
        foreach (var subject in result.Subjects)
        {
            tables.Add(SubjectScores(subject));
            tables.Add(SubjectAnswers(subject));
            tables.Add(QuestionScores(subject));
        }
        tables.Add(ClassAverages(result));
        return Array.AsReadOnly(tables.ToArray());
    }

    private static ReportTable StudentTotals(ReportCalculationResult result)
    {
        var columns = BaseColumns("总分排名");
        columns.Add(ScoreColumn("总分", result.TotalMaximumScore));
        foreach (var subject in result.Subjects)
        {
            columns.Add(ScoreColumn($"{subject.Subject.DisplayName}成绩", subject.Subject.MaximumScore));
            columns.Add(SubjectRankColumn(subject.Subject.DisplayName));
        }

        var rows = result.StudentTotals.Select(row =>
        {
            var cells = BaseCells(row.TotalRank, row.Participant);
            cells.Add(new(Score(row.TotalScore)));
            foreach (var subject in row.Subjects)
            {
                cells.Add(new(Score(subject.Score)));
                cells.Add(new(subject.Rank.ToString()));
            }
            return new ReportTableRow(Array.AsReadOnly(cells.ToArray()));
        }).ToArray();

        var footer = BaseFooter();
        footer.Add(Mean(result.TotalMean));
        foreach (var subject in result.Subjects)
        {
            footer.Add(Mean(subject.SubjectMean));
            footer.Add(string.Empty);
        }
        return Make(ReportTableKind.StudentTotals, "学生成绩表", null, columns, rows, footer);
    }

    private static ReportTable SubjectScores(SubjectTables subject)
    {
        var columns = BaseColumns("排名");
        columns.Add(new($"成绩（满分 {Score(subject.Subject.MaximumScore)}）"));
        var rows = subject.Scores.Select(row =>
        {
            var cells = BaseCells(row.Rank, row.Participant);
            cells.Add(new(Score(row.Score)));
            return new ReportTableRow(Array.AsReadOnly(cells.ToArray()));
        }).ToArray();
        var footer = BaseFooter();
        footer.Add(Mean(subject.SubjectMean));
        return Make(ReportTableKind.SubjectScores, $"{subject.Subject.DisplayName}学生成绩表",
            subject.Subject.SubjectId, columns, rows, footer);
    }

    private static ReportTable SubjectAnswers(SubjectTables subject)
    {
        var columns = BaseColumns("排名");
        columns.Add(new($"成绩（满分 {Score(subject.Subject.MaximumScore)}）"));
        foreach (var question in subject.Subject.Questions)
            columns.Add(new($"第 {question.QuestionNo} 题", 150));
        var rows = subject.Answers.Select(row =>
        {
            var cells = BaseCells(row.Rank, row.Participant);
            cells.Add(new(Score(row.Score)));
            cells.AddRange(row.Answers.Select(answer => new ReportTableCell(
                ReportAnswerText.Format(answer.Text), !answer.IsCompletelyCorrect)));
            return new ReportTableRow(Array.AsReadOnly(cells.ToArray()));
        }).ToArray();
        return Make(ReportTableKind.SubjectAnswers, $"{subject.Subject.DisplayName}学生答案表",
            subject.Subject.SubjectId, columns, rows, null);
    }

    private static ReportTable QuestionScores(SubjectTables subject)
    {
        var columns = BaseColumns("排名");
        columns.Add(new($"成绩（满分 {Score(subject.Subject.MaximumScore)}）"));
        foreach (var question in subject.Subject.Questions)
            columns.Add(new($"第 {question.QuestionNo} 题（满分 {Score(question.MaximumScore)}）"));
        var rows = subject.QuestionScores.Select(row =>
        {
            var cells = BaseCells(row.Rank, row.Participant);
            cells.Add(new(Score(row.Score)));
            cells.AddRange(row.Questions.Select(question => new ReportTableCell(Score(question.Score), !question.IsFullScore)));
            return new ReportTableRow(Array.AsReadOnly(cells.ToArray()));
        }).ToArray();
        var footer = BaseFooter();
        footer.Add(Mean(subject.SubjectMean));
        footer.AddRange(subject.QuestionMeans.Select(question => Mean(question.Mean)));
        return Make(ReportTableKind.QuestionScores, $"{subject.Subject.DisplayName}学生小题得分表",
            subject.Subject.SubjectId, columns, rows, footer);
    }

    private static ReportTable ClassAverages(ReportCalculationResult result)
    {
        var columns = new List<ReportTableColumn> { new("班级", 40) };
        columns.Add(ScoreColumn("总平均分", result.TotalMaximumScore));
        columns.Add(new("总平均分排名", 92));
        foreach (var subject in result.Subjects)
        {
            columns.Add(ScoreColumn($"{subject.Subject.DisplayName}平均分", subject.Subject.MaximumScore));
            columns.Add(SubjectRankColumn(subject.Subject.DisplayName));
        }
        var rows = result.ClassAverages.Select(row =>
        {
            var cells = new List<ReportTableCell> { new(row.ClassNumber) };
            cells.Add(new(Mean(row.TotalMean)));
            cells.Add(new(row.TotalRank?.ToString() ?? string.Empty));
            foreach (var subject in row.Subjects)
            {
                cells.Add(new(Mean(subject.Mean)));
                cells.Add(new(subject.Rank?.ToString() ?? string.Empty));
            }
            return new ReportTableRow(Array.AsReadOnly(cells.ToArray()));
        }).ToArray();
        return Make(ReportTableKind.ClassAverages, "班级平均分表", null, columns, rows, null);
    }

    // 三科总表在最小窗口也要放下 12 位准考证号、四字姓名、两位班级和三位排名。
    private static List<ReportTableColumn> BaseColumns(string rankHeader) =>
        [new(rankHeader, 68), new("准考证号", 120), new("姓名", 72), new("班级", 42)];

    private static ReportTableColumn SubjectRankColumn(string subject) =>
        new($"{subject}排名", 48) { DisplayHeader = "排名" };

    private static ReportTableColumn ScoreColumn(string title, Exam.Domain.Scoring.ExactRational maximum)
    {
        var detail = $"满分 {Score(maximum)}";
        return new($"{title}（{detail}）", 86) { DisplayHeader = $"{title}\n{detail}" };
    }

    private static List<ReportTableCell> BaseCells(int rank, ReportParticipant participant) =>
        [new(rank.ToString()), new(participant.ExamNumber), new(participant.DisplayName), new(participant.ClassNumber)];

    private static List<string> BaseFooter() => [string.Empty, string.Empty, string.Empty, string.Empty];

    private static string Score(Exam.Domain.Scoring.ExactRational score) => score.ToString();
    private static string Mean(ReportMean? mean) => mean?.Display ?? "无有效样本";

    private static ReportTable Make(ReportTableKind kind, string title, string? subjectId,
        List<ReportTableColumn> columns, ReportTableRow[] rows, List<string>? footer) =>
        new(kind, title, subjectId, Array.AsReadOnly(columns.ToArray()), Array.AsReadOnly(rows),
            footer is null ? null : Array.AsReadOnly(footer.ToArray()));
}
