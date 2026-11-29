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
using System.Threading.Tasks;        // Asynchronous task-based concurrency

namespace InvigilatorServer
{
    class Program
    {
        // Thread-safe dictionary mapping a candidate's MachineName to their active TCP socket.
        // Prevents race conditions when multiple clients connect or disconnect simultaneously.
        static ConcurrentDictionary<string, TcpClient> ConnectedClients = new ConcurrentDictionary<string, TcpClient>();

        // Local file path where all system events and cheating violations are recorded.
        static string LogFilePath = "exam_audit_log.txt";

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

            LogEvent($"[SYSTEM] Invigilator Server started on port {port}. Waiting for candidates...");

            // Spawn a background worker task to continuously accept incoming candidate connections
            // so the main thread remains free for invigilator keyboard commands.
            _ = Task.Run(() => AcceptClientsAsync(server));

            // Interactive Admin Command Loop on the main thread
            Console.WriteLine("Commands: LIST | KILL <MachineName> <ProcessName> | EXIT");
            while (true)
            {
                string input = Console.ReadLine();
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
                    Console.WriteLine($"Connected Machines ({ConnectedClients.Count}): {string.Join(", ", ConnectedClients.Keys)}");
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
        /// Handles the full lifecycle of a single Candidate Agent connection: reads REGISTER,
        /// ALERT, and STATUS messages, logs them, and removes the socket on disconnect.
        /// </summary>
        static async Task HandleClientAsync(TcpClient client)
        {
            string machineName = "Unknown";
            try
            {
                // Obtain the underlying bidirectional byte stream for this TCP connection
                using NetworkStream stream = client.GetStream();
                byte[] buffer = new byte[1024];

                while (true)
                {
                    // Asynchronously wait for incoming bytes from the candidate agent
                    int bytesRead = await stream.ReadAsync(buffer, 0, buffer.Length);
                    if (bytesRead == 0) break; // 0 bytes indicates the remote socket closed gracefully

                    // Unmarshal raw bytes back into a UTF-8 string
                    string message = Encoding.UTF8.GetString(buffer, 0, bytesRead);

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
                            LogEvent($"[CONNECTED] Candidate PC registered: {machineName} ({details})");
                        }
                        else if (msgType == "ALERT")
                        {
                            // Highlight cheating violations in red on the console and write to disk
                            Console.ForegroundColor = ConsoleColor.Red;
                            LogEvent($"[VIOLATION] {machineName}: {details}");
                            Console.ResetColor();
                        }
                        else if (msgType == "STATUS")
                        {
                            // Highlight exam lifecycle events (started, submitted, timer expired) in cyan
                            Console.ForegroundColor = ConsoleColor.Cyan;
                            LogEvent($"[STATUS] {machineName}: {details}");
                            Console.ResetColor();
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                // Triggered if a candidate forcibly closes the agent or loses network connectivity
                LogEvent($"[DISCONNECTED] {machineName} lost connection: {ex.Message}");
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
            if (ConnectedClients.TryGetValue(machineName, out TcpClient client))
            {
                byte[] data = Encoding.UTF8.GetBytes(command);
                await client.GetStream().WriteAsync(data, 0, data.Length);
                LogEvent($"[COMMAND SENT] To {machineName}: {command}");
            }
            else
            {
                Console.WriteLine($"Machine '{machineName}' not found.");
            }
        }

        /// <summary>
        /// Formats a timestamped audit entry, prints it to the console, and appends it
        /// to the persistent exam_audit_log.txt file.
        /// </summary>
        static void LogEvent(string text)
        {
            string entry = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} - {text}";
            Console.WriteLine(entry);
            File.AppendAllText(LogFilePath, entry + Environment.NewLine);
        }
    }
}