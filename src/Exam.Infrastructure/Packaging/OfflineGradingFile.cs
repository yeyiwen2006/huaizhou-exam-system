using System.Text.Json;
using System.Text;
using Exam.Contracts.Common;
using Exam.Contracts.Grading;
using Exam.Contracts.Versioning;

namespace Exam.Infrastructure.Packaging;

// Private material for the person publishing the exam. Never attach it to a student package or backup.
public sealed record OfflineGradingFile(string ServerId, GradingMaterialSnapshot Material)
{
    public static string SaveFromArchive(string source, string serverId, ExamVersionSnapshot published,
        PaperMaterialsArchiveResult archive)
    {
        if (archive.Materials is not { } materials || archive.Manifest?.ExamId != published.ExamId ||
            archive.Manifest.PaperVersion != published.Versions.PaperVersion ||
            materials.Resolve("manifest.json") is not { } manifest ||
            materials.Resolve("server-only/answer-key.json") is not { } answers)
            return "当前材料未包含完整的计分信息，未生成计分文件。";
        return Save(source, serverId, published, Encoding.UTF8.GetString(materials.Read(manifest)).TrimStart('\uFEFF'),
            Encoding.UTF8.GetString(materials.Read(answers)).TrimStart('\uFEFF'));
    }

    public static string Save(string source, string serverId, ExamVersionSnapshot published,
        string manifestJson, string answerKeyJson, bool inPreview = false)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(serverId) || published.Grading is null)
                return "未取得计分版本信息，未生成计分文件。";
            var zip = source.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && File.Exists(source);
            var directory = zip ? Path.GetDirectoryName(Path.GetFullPath(source))! :
                inPreview ? source : Path.Combine(source, "server-only");
            var file = new OfflineGradingFile(serverId, new(published.ExamId, published.Versions.PaperVersion,
                published.Versions.GradingVersion, published.Grading.RuleSetId, manifestJson, answerKeyJson));
            var prefix = zip ? Path.GetFileNameWithoutExtension(source) + "-" : "";
            var name = $"{prefix}计分文件-试卷{file.Material.PaperVersion}-规则{file.Material.GradingVersion}";
            var path = Path.Combine(directory, name + ".examscore");
            if (File.Exists(path)) path = Path.Combine(directory, $"{name}-{DateTime.Now:yyyyMMdd-HHmmssfff}.examscore");
            var temp = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".examscore.partial");
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(stream, file, JsonDefaults.Create());
                    stream.Flush(true);
                }
                File.Move(temp, path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
            return $"计分文件含标准答案，请妥善保管。已保存到 {path}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return "计分文件未保存，请检查材料所在目录的写入权限。服务器发布已成功。";
        }
    }
}
