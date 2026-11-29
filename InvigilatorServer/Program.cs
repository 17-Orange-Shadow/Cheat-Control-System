/*
 * ============================================================================
 * PROJECT: Exam / HR Assessment Cheat-Control System (Invigilator Server)
 * COURSE:  CCS 3301 - Systems Programming
 * 
 * OVERVIEW:
 * This server acts as the central monitoring console for exam invigilators.
 * It uses TCP Sockets (Interprocess Communication over a network) to accept
 * concurrent connections from multiple candidate PCs, receives real-time 
 * violation alerts, writes tamper-evident audit logs to disk, and dispatches
 * remote process-termination commands back to specific candidate machines.
 * 
 * KEY OS & SYSTEMS CONCEPTS DEMONSTRATED:
 * - Network IPC: Full-duplex client-server communication using TcpListener.
 * - Concurrency & Multithreading: Asynchronous tasks (Task.Run) to handle 
 *   multiple candidate connections simultaneously without blocking I/O.
 * - Thread Synchronization: ConcurrentDictionary prevents race conditions 
 *   when multiple threads add/remove connected machines at the same time.
 * - File System I/O: Persistent audit trail logging using System.IO.
 * ============================================================================
 */

using System;
using System.Collections.Concurrent; // Thread-safe collections for multi-threaded socket handling
using System.IO;                     // File I/O operations for writing persistent exam audit logs
using System.Net;                    // IP addressing (IPAddress.Any)
using System.Net.Sockets;            // TCP Socket primitives (TcpListener, TcpClient, NetworkStream)
using System.Text;                   // UTF-8 byte-to-string marshaling for network transmission
using System.Text.RegularExpressions;// Extracting process name and PID from violation messages
using System.Threading.Tasks;        // Asynchronous task-based concurrency

namespace InvigilatorServer
{
    class Program
    {
        // Thread-safe dictionary mapping a candidate's MachineName to their active TCP socket.
        // Prevents race conditions when multiple clients connect or disconnect simultaneously.
        static readonly ConcurrentDictionary<string, TcpClient> ConnectedClients = new ConcurrentDictionary<string, TcpClient>();

        // Synchronization lock so concurrent client tasks do not interleave console colors or file writes.
        static readonly object ConsoleLock = new object();

        // Local file path where all system events and cheating violations are recorded.
        static readonly string LogFilePath = "exam_audit_log.txt";

        /// <summary>
        /// Entry point for the Invigilator Server. Starts the TCP listener on port 5000,
        /// launches the background client-accept loop, and processes interactive admin commands.
        /// </summary>
        static async Task Main(string[] args)
        {
            int port = 5000;

            // Bind the TCP listener to port 5000 across all available network interfaces (LAN/Wi-Fi/Localhost)
            TcpListener server = new TcpListener(IPAddress.Any, port);
            server.Start();

            Console.WriteLine("==========================================================================================");
            Console.WriteLine("  INVIGILATOR SERVER DASHBOARD  |  Port: 5000  |  Commands: LIST | KILL <Machine> <Proc> | EXIT");
            Console.WriteLine("==========================================================================================");
            PrintTableHeader();
            LogTableRow("SYSTEM", "Server", "-", "-", $"Listening on port {port}. Waiting for candidates...", ConsoleColor.Gray);

            // Spawn a background worker task to continuously accept incoming candidate connections
            // so the main thread remains free for invigilator keyboard commands.
            _ = Task.Run(() => AcceptClientsAsync(server));

            // Interactive Admin Command Loop on the main thread
            while (true)
            {
                string? input = Console.ReadLine();
                if (string.IsNullOrWhiteSpace(input)) continue;

                // Parse admin input into command keyword and arguments
                string[] parts = input.Split(' ', 3);
                string cmd = parts[0].ToUpper();

                if (cmd == "EXIT")
                {
                    break;
                }
                else if (cmd == "LIST")
                {
                    // Display all currently connected candidate PCs
                    string machines = ConnectedClients.IsEmpty ? "None" : string.Join(", ", ConnectedClients.Keys);
                    LogTableRow("SYSTEM", "Server", "-", "-", $"Connected ({ConnectedClients.Count}): {machines}", ConsoleColor.White);
                }
                else if (cmd == "KILL" && parts.Length == 3)
                {
                    // Send a remote kill instruction over the network socket to the target PC
                    await SendCommandToClient(parts[1], $"CMD_KILL|{parts[2]}");
                }
            }
        }

        /// <summary>
        /// Continuously accepts incoming TCP connections from Candidate Agents and spawns
        /// an independent asynchronous worker task for each connected machine.
        /// </summary>
        static async Task AcceptClientsAsync(TcpListener server)
        {
            while (true)
            {
                // Suspend asynchronously until a candidate connects, then hand off to a dedicated handler task
                TcpClient client = await server.AcceptTcpClientAsync();
                _ = Task.Run(() => HandleClientAsync(client));
            }
        }

        /// <summary>
        /// Handles the full lifecycle of a single Candidate Agent connection: reads newline-framed
        /// REGISTER, ALERT, and STATUS messages, logs them in a formatted table, and cleans up on disconnect.
        /// </summary>
        static async Task HandleClientAsync(TcpClient client)
        {
            string machineName = "Unknown";
            try
            {
                // Obtain the underlying bidirectional byte stream and frame messages by newline
                using NetworkStream stream = client.GetStream();
                using StreamReader reader = new StreamReader(stream, Encoding.UTF8);

                while (true)
                {
                    // Read one complete newline-delimited message (prevents concatenated TCP packets)
                    string? message = await reader.ReadLineAsync();
                    if (message == null) break; // null indicates the remote socket closed gracefully
                    if (string.IsNullOrWhiteSpace(message)) continue;

                    // Custom application protocol format: MESSAGE_TYPE|MachineName|Details
                    string[] parts = message.Split('|', 3);

                    if (parts.Length >= 2)
                    {
                        string msgType = parts[0];
                        machineName = parts[1];
                        string details = parts.Length == 3 ? parts[2] : "";

                        if (msgType == "REGISTER")
                        {
                            // Store the candidate's active socket reference for future remote commands
                            ConnectedClients[machineName] = client;
                            LogTableRow("CONNECTED", machineName, "-", "-", details, ConsoleColor.Green);
                        }
                        else if (msgType == "ALERT")
                        {
                            // Parse process name and PID (if present) for clean tabular display
                            var (target, pid, summary) = ParseAlertDetails(details);
                            LogTableRow("VIOLATION", machineName, target, pid, summary, ConsoleColor.Red);
                        }
                        else if (msgType == "STATUS")
                        {
                            // Highlight exam lifecycle events (started, submitted, timer expired) in cyan
                            LogTableRow("STATUS", machineName, "MockExamApp", "-", details, ConsoleColor.Cyan);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                // Triggered if a candidate forcibly closes the agent or loses network connectivity
                LogTableRow("DISCONN", machineName, "-", "-", ex.Message, ConsoleColor.DarkYellow);
            }
            finally
            {
                // Clean up OS socket descriptors and remove the machine from the active list
                ConnectedClients.TryRemove(machineName, out _);
                client.Close();
            }
        }

        /// <summary>
        /// Looks up an active candidate socket by machine name and transmits a remote
        /// administrative command (e.g., CMD_KILL|notepad) over TCP.
        /// </summary>
        static async Task SendCommandToClient(string machineName, string command)
        {
            if (ConnectedClients.TryGetValue(machineName, out TcpClient? client))
            {
                byte[] data = Encoding.UTF8.GetBytes(command);
                await client.GetStream().WriteAsync(data, 0, data.Length);
                LogTableRow("COMMAND", machineName, command.Replace("CMD_KILL|", ""), "-", "Remote kill sent", ConsoleColor.Yellow);
            }
            else
            {
                LogTableRow("SYSTEM", machineName, "-", "-", "Machine not found", ConsoleColor.DarkYellow);
            }
        }

        /// <summary>
        /// Extracts Target (process name or feature) and PID from an ALERT detail string
        /// so violation rows align cleanly in the console table.
        /// </summary>
        static (string Target, string Pid, string Summary) ParseAlertDetails(string details)
        {
            var procMatch = Regex.Match(details, @"^Forbidden app '([^']+)' \(PID: (\d+)\) detected and terminated\.$");
            if (procMatch.Success)
            {
                return (procMatch.Groups[1].Value, procMatch.Groups[2].Value, "Terminated forbidden app");
            }

            var explorerMatch = Regex.Match(details, @"^Forbidden app 'explorer' \(File Explorer window x(\d+)\) closed\.$");
            if (explorerMatch.Success)
            {
                return ("FileExplorer", "-", $"Closed {explorerMatch.Groups[1].Value} window(s)");
            }

            if (details.StartsWith("Clipboard content", StringComparison.OrdinalIgnoreCase))
            {
                return ("Clipboard", "-", "Cleared copied content");
            }

            if (details.StartsWith("Blocked ", StringComparison.OrdinalIgnoreCase))
            {
                return ("InputHook", "-", details);
            }

            var adminMatch = Regex.Match(details, @"^Admin remotely terminated '([^']+)'\.$");
            if (adminMatch.Success)
            {
                return (adminMatch.Groups[1].Value, "-", "Terminated by admin");
            }

            return ("-", "-", details);
        }

        /// <summary>
        /// Prints the fixed-width column header for the Invigilator Server event table.
        /// </summary>
        static void PrintTableHeader()
        {
            lock (ConsoleLock)
            {
                Console.WriteLine($"{"TIME",-8} | {"EVENT",-9} | {"MACHINE",-15} | {"TARGET",-14} | {"PID",-6} | DETAILS");
                Console.WriteLine(new string('-', 90));
            }
        }

        /// <summary>
        /// Formats an event as an aligned table row, writes it to the console with color coding,
        /// and appends a full timestamped entry to exam_audit_log.txt.
        /// </summary>
        static void LogTableRow(string eventType, string machine, string target, string pid, string details, ConsoleColor color)
        {
            DateTime now = DateTime.Now;
            string row = $"{now:HH:mm:ss} | {PadOrTrim(eventType, 9)} | {PadOrTrim(machine, 15)} | {PadOrTrim(target, 14)} | {PadOrTrim(pid, 6)} | {details}";
            string fileEntry = $"{now:yyyy-MM-dd HH:mm:ss} | {eventType} | {machine} | {target} | {pid} | {details}";

            lock (ConsoleLock)
            {
                Console.ForegroundColor = color;
                Console.WriteLine(row);
                Console.ResetColor();
                File.AppendAllText(LogFilePath, fileEntry + Environment.NewLine);
            }
        }

        /// <summary>
        /// Pads or truncates a column value to a fixed width so table columns stay aligned.
        /// </summary>
        static string PadOrTrim(string value, int width)
        {
            if (value.Length > width)
            {
                return value.Substring(0, width - 2) + "..";
            }
            return value.PadRight(width);
        }
    }
}
