using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Exam.Contracts.Participation;
using Microsoft.Win32.SafeHandles;

namespace Exam.Student.Core;

/// <summary>
/// 登录窗口留在原桌面。验证成功后由登录进程守护独立考试桌面，
/// 考试界面退出或异常终止时恢复原桌面。
/// </summary>
internal static class ExamDesktopSession
{
    private const string ChildArgument = "--exam-desktop";
    private const string Prefix = "HuaizhouExam-";
    private const uint DesktopAccess = 0x01ff;
    private static NamedPipeClientStream? _startup;
    private static SafeProcessHandle? _guardian;
    private static System.Windows.Threading.DispatcherTimer? _guardianTimer;

    internal static int Run(string[] args, Func<StudentSessionResult?, int> application)
    {
        if (args.Length == 4 && args[0] == ChildArgument)
            return RunChild(args, application);
        if (args.Length != 0) throw new InvalidOperationException("不支持的学生端启动参数。");
        using var singleton = new Mutex(true, "Local\\HuaizhouExam.StudentDesktop", out var first);
        if (!first) return 0;
        try { return application(null); }
        finally { singleton.ReleaseMutex(); }
    }

    private static int RunChild(string[] args, Func<StudentSessionResult?, int> application)
    {
        var desktopName = args[1];
        if (!ValidName(desktopName) || CurrentDesktopName() != desktopName ||
            !int.TryParse(args[2], out var parentId) || parentId <= 0 || parentId == Environment.ProcessId ||
            string.IsNullOrWhiteSpace(args[3]) || args[3].Contains('\\') || args[3].StartsWith(Prefix, StringComparison.Ordinal))
            throw new InvalidOperationException("考试桌面启动身份不匹配。");
        using var original = Native.OpenDesktopW(args[3], 0, false, 0x0101);
        _guardian = Native.OpenProcess(0x00100000, false, parentId);
        if (original.IsInvalid || _guardian.IsInvalid || Native.WaitForSingleObject(_guardian, 0) != 0x102)
            throw new InvalidOperationException("桌面恢复进程未就绪。");
        _startup = new NamedPipeClientStream(".", desktopName, PipeDirection.InOut);
        try
        {
            _startup.Connect(10000);
            using var reader = new StreamReader(_startup, Encoding.UTF8, leaveOpen: true);
            var session = JsonSerializer.Deserialize<StudentSessionResult>(reader.ReadLine() ?? "")
                ?? throw new InvalidDataException("未收到考生登录信息。");
            return application(session);
        }
        finally
        {
            _guardianTimer?.Stop();
            _startup?.Dispose(); _startup = null;
            _guardian.Dispose(); _guardian = null;
            // The guardian also restores this after termination, including abnormal exits.
            Native.SwitchDesktop(original);
        }
    }

    internal static void WindowReady()
    {
        if (_startup is null || _guardian is null) return;
        _startup.WriteByte(1);
        _startup.Dispose();
        _startup = null;
        _guardianTimer = new() { Interval = TimeSpan.FromSeconds(1) };
        _guardianTimer.Tick += (_, _) =>
        {
            if (_guardian is not null && Native.WaitForSingleObject(_guardian, 0) != 0x102)
            {
                _guardianTimer.Stop();
                if (System.Windows.Application.Current.MainWindow is Exam.Student.MainWindow window)
                    window.PrepareForApplicationExit();
                System.Windows.Application.Current.Shutdown(1);
            }
        };
        _guardianTimer.Start();
    }

    // 桌面守护持续到考生退出登录，使用独立线程，避免占用登录窗口或复用线程池的桌面上下文。
    internal static Task<int> RunExamAsync(StudentSessionResult session) =>
        Task.Factory.StartNew(() => RunGuardian(session), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);

    // 只把本次登录结果交给刚创建的考试进程，不写入命令行或临时文件。
    // 子进程加载完选考窗口后回送就绪信号，再切换可见桌面。
    private static async Task SendLoginAsync(NamedPipeServerStream pipe, uint childId, StudentSessionResult session)
    {
        await pipe.WaitForConnectionAsync();
        if (!Native.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var clientId) || clientId != childId)
            throw new IOException("考试界面进程不匹配。");
        await pipe.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(session) + "\n"));
        var ready = new byte[1];
        await pipe.ReadExactlyAsync(ready);
        if (ready[0] != 1) throw new IOException("考试界面未就绪。");
    }

    private static int RunGuardian(StudentSessionResult session)
    {
        using var original = Native.OpenInputDesktop(0, false, 0x0101);
        if (original.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        var originalName = ObjectName(original.DangerousGetHandle());
        if (originalName.StartsWith(Prefix, StringComparison.Ordinal)) throw new InvalidOperationException("考试桌面已经开启。");
        var name = Prefix + Guid.NewGuid().ToString("N");
        using var desktop = Native.CreateDesktopW(name, null, nint.Zero, 0, DesktopAccess, nint.Zero);
        if (desktop.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var child = StartOnDesktop(name, Environment.ProcessId, originalName, out var childId);
        var activated = false;
        try
        {
            var timeout = Stopwatch.StartNew();
            var ready = SendLoginAsync(pipe, childId, session);
            while (!ready.IsCompleted)
            {
                if (Native.WaitForSingleObject(child, 100) != 0x102)
                    throw new IOException("考试界面启动失败。");
                if (timeout.Elapsed > TimeSpan.FromSeconds(45)) throw new TimeoutException("考试界面启动超时。");
            }
            ready.GetAwaiter().GetResult();
            pipe.Dispose();
            if (!Native.SwitchDesktop(desktop)) throw new Win32Exception(Marshal.GetLastWin32Error());
            activated = true;
            while (Native.WaitForSingleObject(child, 250) == 0x102)
            {
                // Secure desktops (lock/sign-in/UAC) remain controlled by Windows.
                // Restore our UI only if Windows returned to this session's original desktop.
                using var input = Native.OpenInputDesktop(0, false, 0x0001);
                if (!input.IsInvalid && ObjectName(input.DangerousGetHandle()) == originalName)
                    Native.SwitchDesktop(desktop);
            }
            if (!Native.GetExitCodeProcess(child, out var code)) return 1;
            return unchecked((int)code);
        }
        finally
        {
            // Only terminate the exact UI process created by this guardian, never a
            // process selected by name. Before activation it has no exam interaction.
            if (!activated && Native.WaitForSingleObject(child, 0) == 0x102)
            {
                Native.TerminateProcess(child, 1);
                Native.WaitForSingleObject(child, 5000);
            }
            if (activated)
            {
                // Unlock may happen after the UI exits. Keep the restore handle alive
                // while Windows owns a secure desktop; do not leave an empty exam desktop.
                while (!Native.SwitchDesktop(original)) Thread.Sleep(250);
            }
        }
    }

    private static SafeProcessHandle StartOnDesktop(string desktop, int parentId, string originalName, out uint childId)
    {
        var executable = Environment.ProcessPath ?? throw new IOException("学生端启动路径不可用。");
        var assembly = typeof(ExamDesktopSession).Assembly.Location;
        var command = Quote(executable);
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            command += " " + Quote(assembly);
        command += $" {ChildArgument} {desktop} {parentId} " + Quote(originalName);
        var startup = new Native.StartupInfo { Size = Marshal.SizeOf<Native.StartupInfo>(), Desktop = desktop };
        if (!Native.CreateProcessW(executable, new StringBuilder(command), nint.Zero, nint.Zero, false,
                0x08000000, nint.Zero, AppContext.BaseDirectory, ref startup, out var process))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        Native.CloseHandle(process.Thread);
        childId = process.ProcessId;
        return new SafeProcessHandle(process.Process, true);
    }

    private static string Quote(string value)
    {
        if (value.Contains('"') || value.Contains('\r') || value.Contains('\n') || value.EndsWith('\\'))
            throw new IOException("启动参数格式无效。");
        return "\"" + value + "\"";
    }
    internal static bool ValidName(string name) => name.StartsWith(Prefix, StringComparison.Ordinal) &&
        name.Length == Prefix.Length + 32 && name[Prefix.Length..].All(char.IsAsciiHexDigit);
    private static string CurrentDesktopName() => ObjectName(Native.GetThreadDesktop(Native.GetCurrentThreadId()));
    private static string ObjectName(nint handle)
    {
        var name = new StringBuilder(256);
        if (!Native.GetUserObjectInformationW(handle, 2, name, name.Capacity * 2, out _))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return name.ToString();
    }

    private sealed class DesktopHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public DesktopHandle() : base(true) { }
        protected override bool ReleaseHandle() => Native.CloseDesktop(handle);
    }
    private static class Native
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        internal struct StartupInfo
        {
            public int Size;
            public string? Reserved, Desktop, Title;
            public uint X, Y, Width, Height, XChars, YChars, Fill, Flags;
            public ushort ShowWindow, ReservedSize;
            public nint ReservedPointer, Input, Output, Error;
        }
        [StructLayout(LayoutKind.Sequential)]
        internal struct ProcessInformation { public nint Process, Thread; public uint ProcessId, ThreadId; }
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern DesktopHandle CreateDesktopW(string name, string? device, nint mode, uint flags, uint access, nint security);
        [DllImport("user32.dll", SetLastError = true)]
        internal static extern DesktopHandle OpenInputDesktop(uint flags, bool inherit, uint access);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern DesktopHandle OpenDesktopW(string name, uint flags, bool inherit, uint access);
        [DllImport("user32.dll", SetLastError = true)]
        internal static extern bool SwitchDesktop(DesktopHandle desktop);
        [DllImport("user32.dll")] internal static extern bool CloseDesktop(nint desktop);
        [DllImport("user32.dll")] internal static extern nint GetThreadDesktop(uint thread);
        [DllImport("kernel32.dll")] internal static extern uint GetCurrentThreadId();
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern bool GetUserObjectInformationW(nint handle, int index, StringBuilder value, int length, out int needed);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern bool CreateProcessW(string application, StringBuilder command, nint processSecurity,
            nint threadSecurity, bool inherit, uint flags, nint environment, string directory,
            ref StartupInfo startup, out ProcessInformation process);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int id);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint id);
        [DllImport("kernel32.dll")] internal static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);
        [DllImport("kernel32.dll")] internal static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint code);
        [DllImport("kernel32.dll")] internal static extern bool TerminateProcess(SafeProcessHandle process, uint code);
        [DllImport("kernel32.dll")] internal static extern bool CloseHandle(nint handle);
    }
}
