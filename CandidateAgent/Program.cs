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
using System.Linq;            // Querying process names against the blacklist array
using System.Net.Sockets;     // TCP client socket communication
using System.Text;            // UTF-8 string/byte encoding for socket IPC
using System.Threading.Tasks; // Asynchronous polling delays and background command listeners

namespace CandidateAgent
{
    class Program
    {
        // Blacklist of unauthorized process image names (without the .exe extension).
        // 'notepad' and 'calc' are included for safe demonstration during class presentations.
        static readonly string[] Blacklist = { "notepad", "calc", "chrome", "msedge", "discord", "whatsapp" };

        // Shared network stream used to transmit alerts to the Invigilator Server
        static NetworkStream ServerStream;

        // Retrieve the local workstation's NetBIOS/host name from the OS environment
        static string MachineId = Environment.MachineName;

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

                // Continuous OS Process Monitoring Loop
                while (true)
                {
                    ScanAndEnforceProcesses();

                    // Suspend execution for 2000ms to prevent excessive CPU utilization
                    await Task.Delay(2000);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Connection error: {ex.Message}");
            }
        }

        // Queries the OS kernel for all active processes and terminates any found on the blacklist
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

        // Background listener that processes remote administrative commands sent by the Invigilator Server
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

        // Helper method to serialize string messages into UTF-8 bytes and write to the TCP socket
        static async Task SendMessageAsync(string message)
        {
            if (ServerStream != null && ServerStream.CanWrite)
            {
                byte[] data = Encoding.UTF8.GetBytes(message);
                await ServerStream.WriteAsync(data, 0, data.Length);
            }
        }
    }
}