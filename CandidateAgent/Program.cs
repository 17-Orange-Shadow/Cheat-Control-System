/*
 * ============================================================================
 * PROJECT: Exam / HR Assessment Cheat-Control System (Candidate Client Agent)
 * COURSE:  CCS 3301 - Systems Programming
 * 
 * OVERVIEW:
 * This background monitoring agent runs on each candidate's workstation during
 * an exam or HR assessment. It queries the Operating System's process table
 * at regular intervals, forcibly terminates unauthorized applications (such as
 * browsers or messaging apps), reports violations to the Invigilator Server
 * via TCP sockets, and executes remote kill commands issued by the invigilator.
 * 
 * KEY OS & SYSTEMS CONCEPTS DEMONSTRATED:
 * - Process Management: Enumerating OS Process Control Blocks (PCBs) via 
 *   Process.GetProcesses() and invoking kernel termination via Process.Kill().
 * - System Environment Inspection: Querying host identity and OS metadata 
 *   using the System.Environment class.
 * - Network IPC Client: Maintaining a persistent TCP socket stream to report
 *   telemetry and receive asynchronous remote commands.
 * ============================================================================
 */

using System;
using System.Diagnostics;     // OS Process inspection and termination (System.Diagnostics.Process)
using System.IO;              // Resolving MockExamApp executable/project paths
using System.IO.Pipes;        // Local Named Pipe IPC with MockExamApp
using System.Linq;            // Querying process names against the blacklist array
using System.Net.Sockets;     // TCP client socket communication
using System.Runtime.InteropServices; // Win32 P/Invoke for user32.dll clipboard sanitization
using System.Text;            // UTF-8 string/byte encoding for socket IPC
using System.Threading;       // CancellationTokenSource and SemaphoreSlim for timer & socket sync
using System.Threading.Tasks; // Asynchronous polling delays and background command listeners

namespace CandidateAgent
{
    class Program
    {
        // Blacklist of unauthorized process image names (without the .exe extension, lowercase).
        // Categorized across browsers, AI assistants, messaging apps, editors, and utilities.
        // Note: 'explorer' is handled separately via Win32 window closing so the Windows taskbar stays intact.
        static readonly string[] Blacklist =
        {
            // Browsers
            "chrome", "msedge", "firefox", "brave", "opera",
            // AI Assistants & Coding Tools
            "claude", "chatgpt", "copilot", "antigravity", "cursor", "code", "perplexity",
            // Messaging & Communication
            "discord", "whatsapp", "whatsapp.root", "telegram", "slack", "teams", "ms-teams",
            // Editors, Notes & Utilities
            "notepad", "notepad++", "calc", "calculatorapp", "wordpad", "winword", "onenote", "obsidian", "snippingtool"
        };

        const string ExamPipeName = "ExamControlPipe";
        const string ExamAppProcessName = "MockExamApp";

        // Shared network stream used to transmit alerts to the Invigilator Server
        static NetworkStream? ServerStream;
        static readonly SemaphoreSlim SendLock = new SemaphoreSlim(1, 1);

        // Active exam countdown cancellation source & enforcement state
        static CancellationTokenSource? ExamTimerCts;
        static readonly object TimerLock = new object();
        static volatile bool ExamActive = false;

        // Retrieve the local workstation's NetBIOS/host name from the OS environment
        static string MachineId = Environment.MachineName;

        // Win32 user32.dll P/Invoke declarations for OS-level clipboard sanitization
        [DllImport("user32.dll", SetLastError = true)]
        static extern bool OpenClipboard(IntPtr hWndNewOwner);

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool EmptyClipboard();

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool CloseClipboard();

        [DllImport("user32.dll")]
        static extern int CountClipboardFormats();

        // Win32 user32.dll P/Invoke declarations to close File Explorer windows (CabinetWClass) safely
        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern IntPtr FindWindowEx(IntPtr hwndParent, IntPtr hwndChildAfter, string lpszClass, string? lpszWindow);

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        const uint WM_CLOSE = 0x0010;

        // Win32 user32.dll & kernel32.dll P/Invoke declarations for low-level keyboard & mouse hooks
        delegate IntPtr LowLevelHookProc(int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        static extern IntPtr SetWindowsHookEx(int idHook, LowLevelHookProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        static extern short GetAsyncKeyState(int vKey);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr GetModuleHandle(string? lpModuleName);

        [DllImport("user32.dll")]
        static extern sbyte GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

        [DllImport("user32.dll")]
        static extern bool TranslateMessage(ref MSG lpMsg);

        [DllImport("user32.dll")]
        static extern IntPtr DispatchMessage(ref MSG lpMsg);

        [StructLayout(LayoutKind.Sequential)]
        struct POINT { public int x; public int y; }

        [StructLayout(LayoutKind.Sequential)]
        struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public POINT pt;
        }

        const int WH_KEYBOARD_LL = 13;
        const int WH_MOUSE_LL = 14;
        const int WM_KEYDOWN = 0x0100;
        const int WM_SYSKEYDOWN = 0x0104;
        const int WM_MOUSEMOVE = 0x0200;
        const int WM_LBUTTONDOWN = 0x0201;
        const int WM_LBUTTONUP = 0x0202;
        const int WM_RBUTTONDOWN = 0x0204;
        const int WM_RBUTTONUP = 0x0205;
        const int VK_CONTROL = 0x11;

        // Keep static references to hook delegates so GC never collects them while unmanaged hooks are active
        static LowLevelHookProc? KeyboardProcDelegate;
        static LowLevelHookProc? MouseProcDelegate;
        static IntPtr KeyboardHookId = IntPtr.Zero;
        static IntPtr MouseHookId = IntPtr.Zero;

        static bool IsLeftMouseDown;
        static POINT DragStartPoint;
        static DateTime LastInputAlertUtc = DateTime.MinValue;

        /// <summary>
        /// Entry point for the Candidate Agent. Connects to the Invigilator Server over TCP,
        /// registers this workstation, starts background listeners for remote commands and
        /// local exam IPC, and runs the continuous process/clipboard enforcement loop.
        /// </summary>
        static async Task Main(string[] args)
        {
            // Target server IP address ("127.0.0.1" for local testing; replace with Server LAN IP for 2 PCs)
            string serverIp = "127.0.0.1";
            int port = 5000;

            Console.WriteLine($"Starting Exam Proctor Agent on {MachineId}...");

            try
            {
                // Initiate a TCP three-way handshake with the Invigilator Server
                using TcpClient client = new TcpClient();
                await client.ConnectAsync(serverIp, port);
                ServerStream = client.GetStream();

                // Query OS user and version details to register this workstation with the server
                string sysInfo = $"User: {Environment.UserName}, OS: {Environment.OSVersion}";
                await SendMessageAsync($"REGISTER|{MachineId}|{sysInfo}");
                Console.WriteLine("Connected to Invigilator Server. Monitoring active...");

                // Start a background thread to listen for incoming admin commands (e.g., remote kill)
                // without interrupting the local process-scanning loop.
                _ = Task.Run(ListenForServerCommandsAsync);

                // Start a background Named Pipe listener for local IPC with MockExamApp
                _ = Task.Run(ListenForExamAppAsync);

                // Start low-level Win32 keyboard & mouse hooks to block Ctrl+C, Ctrl+A, right-click, and drag-select
                StartInputHooks();

                // Continuous OS Process, File Explorer & Clipboard Monitoring Loop (active only during an exam)
                while (true)
                {
                    if (ExamActive)
                    {
                        ScanAndEnforceProcesses();
                        CloseFileExplorerWindows();
                        SanitizeClipboard();
                    }

                    // Suspend execution for 2000ms to prevent excessive CPU utilization
                    await Task.Delay(2000);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Connection error: {ex.Message}");
            }
        }

        /// <summary>
        /// Queries the OS kernel for all active processes, compares each executable name against
        /// the forbidden Blacklist, forcibly terminates any matches via Win32 TerminateProcess,
        /// and reports each violation to the Invigilator Server.
        /// </summary>
        static void ScanAndEnforceProcesses()
        {
            // Snapshot all currently running processes in the OS
            Process[] runningProcesses = Process.GetProcesses();

            foreach (Process proc in runningProcesses)
            {
                try
                {
                    string procName = proc.ProcessName.ToLower();

                    // Check if the running process matches any forbidden application
                    if (Blacklist.Contains(procName))
                    {
                        int pid = proc.Id; // Capture the OS Process ID (PID) before termination

                        // Invoke OS-level process termination (TerminateProcess syscall on Windows)
                        proc.Kill();
                        proc.WaitForExit(); // Block until the OS confirms resources are reclaimed

                        // Notify the Invigilator Server immediately over the TCP socket
                        string alertMsg = $"Forbidden app '{proc.ProcessName}' (PID: {pid}) detected and terminated.";
                        Console.WriteLine($"[BLOCKED] {alertMsg}");
                        _ = SendMessageAsync($"ALERT|{MachineId}|{alertMsg}");
                    }
                }
                catch
                {
                    // Catch AccessDenied exceptions (e.g., protected kernel/system processes) 
                    // or InvalidOperationException if the process already exited naturally.
                }
            }
        }

        /// <summary>
        /// Prevents copy-pasting during assessments by inspecting the Windows clipboard via
        /// user32.dll P/Invoke. If any clipboard formats are present, it opens and empties
        /// the clipboard, releases the lock, and alerts the Invigilator Server.
        /// </summary>
        static void SanitizeClipboard()
        {
            if (!OperatingSystem.IsWindows()) return;

            try
            {
                // Avoid opening the clipboard or alerting if it is already empty
                if (CountClipboardFormats() == 0) return;

                if (OpenClipboard(IntPtr.Zero))
                {
                    try
                    {
                        if (EmptyClipboard())
                        {
                            string alertMsg = "Clipboard content detected and cleared to prevent copy-pasting.";
                            Console.WriteLine($"[CLIPBOARD] {alertMsg}");
                            _ = SendMessageAsync($"ALERT|{MachineId}|{alertMsg}");
                        }
                    }
                    finally
                    {
                        // Always release the clipboard lock so other Windows apps remain responsive
                        CloseClipboard();
                    }
                }
            }
            catch
            {
                // Ignore transient Win32 clipboard contention errors and retry on the next poll
            }
        }

        /// <summary>
        /// Closes open Windows File Explorer folder windows (Win32 class "CabinetWClass") via WM_CLOSE
        /// without terminating explorer.exe itself, keeping the Windows taskbar and desktop shell intact.
        /// </summary>
        static void CloseFileExplorerWindows()
        {
            if (!OperatingSystem.IsWindows()) return;

            IntPtr hwnd = IntPtr.Zero;
            int closedCount = 0;

            while ((hwnd = FindWindowEx(IntPtr.Zero, hwnd, "CabinetWClass", null)) != IntPtr.Zero)
            {
                if (PostMessage(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero))
                {
                    closedCount++;
                }
            }

            if (closedCount > 0)
            {
                string alertMsg = $"Forbidden app 'explorer' (File Explorer window x{closedCount}) closed.";
                Console.WriteLine($"[BLOCKED] {alertMsg}");
                _ = SendMessageAsync($"ALERT|{MachineId}|{alertMsg}");
            }
        }

        /// <summary>
        /// Spawns a dedicated background thread with a Win32 message loop to install global
        /// low-level keyboard (WH_KEYBOARD_LL) and mouse (WH_MOUSE_LL) hooks on Windows.
        /// </summary>
        static void StartInputHooks()
        {
            if (!OperatingSystem.IsWindows()) return;

            Thread hookThread = new Thread(() =>
            {
                KeyboardProcDelegate = KeyboardHookCallback;
                MouseProcDelegate = MouseHookCallback;

                using Process curProcess = Process.GetCurrentProcess();
                using ProcessModule? curModule = curProcess.MainModule;
                IntPtr moduleHandle = GetModuleHandle(curModule?.ModuleName);

                KeyboardHookId = SetWindowsHookEx(WH_KEYBOARD_LL, KeyboardProcDelegate, moduleHandle, 0);
                MouseHookId = SetWindowsHookEx(WH_MOUSE_LL, MouseProcDelegate, moduleHandle, 0);

                // Win32 low-level hooks require an active message pump on the installing thread
                while (GetMessage(out MSG msg, IntPtr.Zero, 0, 0) > 0)
                {
                    TranslateMessage(ref msg);
                    DispatchMessage(ref msg);
                }

                if (KeyboardHookId != IntPtr.Zero) UnhookWindowsHookEx(KeyboardHookId);
                if (MouseHookId != IntPtr.Zero) UnhookWindowsHookEx(MouseHookId);
            })
            {
                IsBackground = true
            };

            hookThread.Start();
        }

        /// <summary>
        /// Intercepts global keystrokes before any application receives them.
        /// Blocks Ctrl+C, Ctrl+A, Ctrl+X, Ctrl+V, and Ctrl+Insert to prevent copying or selecting all text.
        /// </summary>
        static IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (ExamActive && nCode >= 0 && (wParam == (IntPtr)WM_KEYDOWN || wParam == (IntPtr)WM_SYSKEYDOWN))
            {
                int vkCode = Marshal.ReadInt32(lParam);
                bool ctrlPressed = (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0;

                if (ctrlPressed)
                {
                    string? blockedShortcut = vkCode switch
                    {
                        0x43 => "Ctrl+C",      // Copy
                        0x41 => "Ctrl+A",      // Select All
                        0x58 => "Ctrl+X",      // Cut
                        0x56 => "Ctrl+V",      // Paste
                        0x2D => "Ctrl+Insert", // Legacy Copy
                        _ => null
                    };

                    if (blockedShortcut != null)
                    {
                        ReportInputViolation($"Blocked {blockedShortcut} shortcut.");
                        return (IntPtr)1; // Swallow keystroke
                    }
                }
            }

            return CallNextHookEx(KeyboardHookId, nCode, wParam, lParam);
        }

        /// <summary>
        /// Intercepts global mouse/touchpad events to block right-click context menus and
        /// click-and-drag text highlighting while still allowing normal single clicks.
        /// </summary>
        static IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (ExamActive && nCode >= 0)
            {
                int msg = wParam.ToInt32();

                // Block right-click to prevent opening the "Copy" context menu
                if (msg == WM_RBUTTONDOWN || msg == WM_RBUTTONUP)
                {
                    if (msg == WM_RBUTTONDOWN)
                    {
                        ReportInputViolation("Blocked right-click context menu.");
                    }
                    return (IntPtr)1;
                }

                // Track left button state to allow normal clicks but block drag-selection
                if (msg == WM_LBUTTONDOWN)
                {
                    IsLeftMouseDown = true;
                    DragStartPoint = Marshal.PtrToStructure<POINT>(lParam);
                }
                else if (msg == WM_LBUTTONUP)
                {
                    IsLeftMouseDown = false;
                }
                else if (msg == WM_MOUSEMOVE && IsLeftMouseDown)
                {
                    POINT current = Marshal.PtrToStructure<POINT>(lParam);
                    if (Math.Abs(current.x - DragStartPoint.x) > 5 || Math.Abs(current.y - DragStartPoint.y) > 5)
                    {
                        ReportInputViolation("Blocked mouse/touchpad drag selection.");
                        return (IntPtr)1; // Swallow drag movement while left button is held
                    }
                }
            }

            return CallNextHookEx(MouseHookId, nCode, wParam, lParam);
        }

        /// <summary>
        /// Logs and sends a rate-limited input-blocking violation alert (max once per 1.5s)
        /// so rapid mouse-move or held-key events do not flood the server.
        /// </summary>
        static void ReportInputViolation(string reason)
        {
            DateTime now = DateTime.UtcNow;
            if ((now - LastInputAlertUtc).TotalMilliseconds < 1500) return;
            LastInputAlertUtc = now;

            Console.WriteLine($"[INPUT BLOCKED] {reason}");
            _ = SendMessageAsync($"ALERT|{MachineId}|{reason}");
        }

        /// <summary>
        /// Continuously reads incoming administrative commands (such as CMD_KILL or CMD_OPEN_EXAM)
        /// from the Invigilator Server TCP stream and executes them on the candidate workstation.
        /// </summary>
        static async Task ListenForServerCommandsAsync()
        {
            if (ServerStream == null) return;

            using StreamReader reader = new StreamReader(ServerStream, Encoding.UTF8, leaveOpen: true);
            while (true)
            {
                string? command = await reader.ReadLineAsync();
                if (command == null) break; // Server closed the connection
                if (string.IsNullOrWhiteSpace(command)) continue;

                string[] parts = command.Split('|', 2);

                // Handle remote exam launch command from the invigilator GUI: CMD_OPEN_EXAM
                if (parts[0] == "CMD_OPEN_EXAM")
                {
                    await LaunchMockExamAppAsync();
                }
                // Handle remote process termination command: CMD_KILL|<ProcessName>
                else if (parts[0] == "CMD_KILL" && parts.Length == 2)
                {
                    string targetProc = parts[1].ToLower().Replace(".exe", "");

                    // Find all running instances of the requested process and terminate them
                    foreach (var p in Process.GetProcessesByName(targetProc))
                    {
                        try
                        {
                            p.Kill();
                            await SendMessageAsync($"ALERT|{MachineId}|Admin remotely terminated '{targetProc}'.");
                        }
                        catch
                        {
                            // Ignore if process already exited or access denied
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Locates and launches MockExamApp.exe (or runs MockExamApp.csproj via dotnet run)
        /// when instructed by the invigilator.
        /// </summary>
        static async Task LaunchMockExamAppAsync()
        {
            try
            {
                string baseDir = AppContext.BaseDirectory;
                string cwd = Directory.GetCurrentDirectory();

                string[] exeCandidates =
                {
                    Path.Combine(baseDir, "MockExamApp.exe"),
                    Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "MockExamApp", "bin", "Debug", "net10.0-windows", "MockExamApp.exe")),
                    Path.GetFullPath(Path.Combine(cwd, "..", "MockExamApp", "bin", "Debug", "net10.0-windows", "MockExamApp.exe"))
                };

                string? exePath = exeCandidates.FirstOrDefault(File.Exists);
                if (exePath != null)
                {
                    Process.Start(new ProcessStartInfo { FileName = exePath, UseShellExecute = true });
                }
                else
                {
                    // Fallback to dotnet run --project if MockExamApp.exe hasn't been built yet
                    string[] csprojCandidates =
                    {
                        Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "MockExamApp", "MockExamApp.csproj")),
                        Path.GetFullPath(Path.Combine(cwd, "..", "MockExamApp", "MockExamApp.csproj"))
                    };

                    string? csprojPath = csprojCandidates.FirstOrDefault(File.Exists);
                    if (csprojPath == null)
                    {
                        Console.WriteLine("[EXAM] Could not locate MockExamApp.");
                        await SendMessageAsync($"STATUS|{MachineId}|Failed to locate MockExamApp.");
                        return;
                    }

                    Process.Start(new ProcessStartInfo
                    {
                        FileName = "dotnet",
                        Arguments = $"run --project \"{csprojPath}\"",
                        UseShellExecute = false,
                        CreateNoWindow = false
                    });
                }

                Console.WriteLine("[EXAM] MockExamApp launched by invigilator.");
                await SendMessageAsync($"STATUS|{MachineId}|MockExamApp launched. Waiting for candidate to start.");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[EXAM] Failed to launch MockExamApp: {ex.Message}");
                await SendMessageAsync($"STATUS|{MachineId}|Failed to launch MockExamApp: {ex.Message}");
            }
        }

        /// <summary>
        /// Hosts a local Windows Named Pipe server (ExamControlPipe) to receive START_EXAM,
        /// SUBMIT_EXAM, and TIMEOUT_EXAM lifecycle events from MockExamApp.
        /// </summary>
        static async Task ListenForExamAppAsync()
        {
            byte[] buffer = new byte[256];

            while (true)
            {
                try
                {
                    using var pipeServer = new NamedPipeServerStream(
                        ExamPipeName,
                        PipeDirection.In,
                        1,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous);

                    await pipeServer.WaitForConnectionAsync();
                    int bytesRead = await pipeServer.ReadAsync(buffer, 0, buffer.Length);
                    if (bytesRead == 0) continue;

                    string msg = Encoding.UTF8.GetString(buffer, 0, bytesRead);
                    string[] parts = msg.Split('|', 2);

                    if (parts[0] == "START_EXAM" && parts.Length == 2 && int.TryParse(parts[1], out int durationSeconds) && durationSeconds > 0)
                    {
                        // Activate process, clipboard, and input-hook enforcement for the exam session
                        ExamActive = true;

                        // Cancel any previous timer and issue a fresh CancellationToken for the new exam session
                        CancellationToken token;
                        lock (TimerLock)
                        {
                            ExamTimerCts?.Cancel();
                            ExamTimerCts?.Dispose();
                            ExamTimerCts = new CancellationTokenSource();
                            token = ExamTimerCts.Token;
                        }

                        Console.WriteLine($"[EXAM] Exam started. Enforcement active; auto-close timer set for {durationSeconds}s.");
                        _ = SendMessageAsync($"STATUS|{MachineId}|Exam started ({durationSeconds}s timer).");
                        _ = Task.Run(() => RunExamTimerAsync(durationSeconds, token));
                    }
                    else if (parts[0] == "SUBMIT_EXAM" || parts[0] == "TIMEOUT_EXAM")
                    {
                        // Exam finished: cancel timer and release all blacklisted process/input restrictions
                        lock (TimerLock)
                        {
                            ExamTimerCts?.Cancel();
                        }
                        ExamActive = false;

                        string score = parts.Length == 2 ? parts[1] : "N/A";
                        string reason = parts[0] == "TIMEOUT_EXAM" ? "Time expired" : "Submitted";
                        Console.WriteLine($"[EXAM] {reason} (Score: {score}). Blacklisted processes & input released.");
                        _ = SendMessageAsync($"SCORE|{MachineId}|{score}");
                        _ = SendMessageAsync($"STATUS|{MachineId}|{reason} (Score: {score}). Restrictions released.");
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[PIPE ERROR] {ex.Message}");
                    await Task.Delay(500);
                }
            }
        }

        /// <summary>
        /// Waits for the specified exam duration unless cancelled (e.g., early submission),
        /// then releases restrictions, forcibly closes MockExamApp using Process.Kill(), and notifies the server.
        /// </summary>
        static async Task RunExamTimerAsync(int durationSeconds, CancellationToken token)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(durationSeconds), token);

                // Release all blacklisted processes and input restrictions once the timer expires
                ExamActive = false;

                Process[] examProcs = Process.GetProcessesByName(ExamAppProcessName);
                foreach (Process proc in examProcs)
                {
                    try
                    {
                        proc.Kill();
                        proc.WaitForExit();
                    }
                    catch
                    {
                        // Ignore if MockExamApp already exited on its own
                    }
                }

                Console.WriteLine($"[EXAM] Timer expired ({durationSeconds}s). {ExamAppProcessName} closed and restrictions released.");
                await SendMessageAsync($"STATUS|{MachineId}|Exam timer expired ({durationSeconds}s). Restrictions released.");
            }
            catch (TaskCanceledException)
            {
                // Timer cancelled (e.g., candidate submitted early or restarted exam)
            }
        }

        /// <summary>
        /// Serializes a protocol message to UTF-8 bytes and writes it to the server TCP stream.
        /// Uses SendLock (SemaphoreSlim) so concurrent tasks do not interleave socket writes.
        /// </summary>
        static async Task SendMessageAsync(string message)
        {
            if (ServerStream == null || !ServerStream.CanWrite) return;

            await SendLock.WaitAsync();
            try
            {
                if (ServerStream != null && ServerStream.CanWrite)
                {
                    // Append newline delimiter so the server's StreamReader frames each message cleanly
                    byte[] data = Encoding.UTF8.GetBytes(message + "\n");
                    await ServerStream.WriteAsync(data, 0, data.Length);
                }
            }
            finally
            {
                SendLock.Release();
            }
        }
    }
}