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

        // Active exam countdown cancellation source
        static CancellationTokenSource? ExamTimerCts;
        static readonly object TimerLock = new object();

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

                // Continuous OS Process, File Explorer & Clipboard Monitoring Loop
                while (true)
                {
                    ScanAndEnforceProcesses();
                    CloseFileExplorerWindows();
                    SanitizeClipboard();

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
        /// Continuously reads incoming administrative commands (such as CMD_KILL) from the
        /// Invigilator Server TCP stream and terminates the requested target processes.
        /// </summary>
        static async Task ListenForServerCommandsAsync()
        {
            byte[] buffer = new byte[1024];
            while (true)
            {
                int bytesRead = await ServerStream.ReadAsync(buffer, 0, buffer.Length);
                if (bytesRead == 0) break; // Server closed the connection

                string command = Encoding.UTF8.GetString(buffer, 0, bytesRead);
                string[] parts = command.Split('|', 2);

                // Handle remote process termination command: CMD_KILL|<ProcessName>
                if (parts[0] == "CMD_KILL" && parts.Length == 2)
                {
                    string targetProc = parts[1].ToLower().Replace(".exe", "");

                    // Find all running instances of the requested process and terminate them
                    foreach (var p in Process.GetProcessesByName(targetProc))
                    {
                        p.Kill();
                        await SendMessageAsync($"ALERT|{MachineId}|Admin remotely terminated '{targetProc}'.");
                    }
                }
            }
        }

        /// <summary>
        /// Hosts a local Windows Named Pipe server (ExamControlPipe) to receive START_EXAM and
        /// SUBMIT_EXAM lifecycle events from MockExamApp and coordinate the exam timer.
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
                        // Cancel any previous timer and issue a fresh CancellationToken for the new exam session
                        CancellationToken token;
                        lock (TimerLock)
                        {
                            ExamTimerCts?.Cancel();
                            ExamTimerCts?.Dispose();
                            ExamTimerCts = new CancellationTokenSource();
                            token = ExamTimerCts.Token;
                        }

                        Console.WriteLine($"[EXAM] Exam started. Auto-close timer set for {durationSeconds}s.");
                        _ = SendMessageAsync($"STATUS|{MachineId}|Exam started ({durationSeconds}s timer).");
                        _ = Task.Run(() => RunExamTimerAsync(durationSeconds, token));
                    }
                    else if (parts[0] == "SUBMIT_EXAM")
                    {
                        // Candidate submitted early; cancel the pending auto-close timer
                        lock (TimerLock)
                        {
                            ExamTimerCts?.Cancel();
                        }

                        string score = parts.Length == 2 ? parts[1] : "N/A";
                        Console.WriteLine($"[EXAM] Exam submitted by candidate (Score: {score}).");
                        _ = SendMessageAsync($"STATUS|{MachineId}|Exam submitted (Score: {score}).");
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
        /// then forcibly closes MockExamApp using Process.Kill() and notifies the server.
        /// </summary>
        static async Task RunExamTimerAsync(int durationSeconds, CancellationToken token)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(durationSeconds), token);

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

                Console.WriteLine($"[EXAM] Timer expired ({durationSeconds}s). {ExamAppProcessName} closed.");
                await SendMessageAsync($"STATUS|{MachineId}|Exam timer expired ({durationSeconds}s). {ExamAppProcessName} closed automatically.");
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