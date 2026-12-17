using System.Windows;
using Exam.Contracts.Participation;
using Exam.Student.Core;

namespace Exam.Student;

public static class StudentEntryPoint
{
    [STAThread]
    public static int Main(string[] args)
    {
        // This runs before App's static services, SQLite or any WPF window exists.
        try { return ExamDesktopSession.Run(args, RunApplication); }
        catch (Exception error)
        {
            // 考试桌面尚不可见时，由原桌面上的登录窗口报告启动失败。
            StudentCrashDiagnostics.TryWrite(App.AppDataDirectory, error);
            if (args.Length == 0)
                MessageBox.Show("学生端启动失败，请联系监考人员。", "无法启动", MessageBoxButton.OK, MessageBoxImage.Error);
            return 1;
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static int RunApplication(StudentSessionResult? login)
    {
        var app = new App { Login = login };
        app.InitializeComponent();
        return app.Run();
    }
}
