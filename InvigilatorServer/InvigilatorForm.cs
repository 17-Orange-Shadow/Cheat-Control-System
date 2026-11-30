/*
 * ============================================================================
 * FILE:    InvigilatorForm.cs
 * PROJECT: Exam / HR Assessment Cheat-Control System (Invigilator Server)
 * 
 * OVERVIEW:
 * Windows Forms desktop dashboard for the exam invigilator. Manages the TCP
 * listener (port 5000), tracks connected candidate PCs and their exam scores
 * in a DataGridView, allows launching MockExamApp or killing processes on
 * candidate machines remotely, and renders a color-coded live event table.
 * ============================================================================
 */

using System;
using System.Collections.Concurrent;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace InvigilatorServer
{
    public class InvigilatorForm : Form
    {
        private const int ServerPort = 5000;
        private const string LogFilePath = "exam_audit_log.txt";

        // Thread-safe map of connected candidate machine names to their active TCP sockets
        private readonly ConcurrentDictionary<string, TcpClient> connectedClients = new ConcurrentDictionary<string, TcpClient>();
        private readonly object logLock = new object();

        private TcpListener? listener;

        // UI controls
        private readonly Label lblServerStatus;
        private readonly DataGridView dgvCandidates;
        private readonly DataGridView dgvEvents;
        private readonly TextBox txtProcessName;
        private readonly Button btnOpenExam;
        private readonly Button btnKillProcess;
        private readonly Button btnExportLog;
        private readonly Button btnClearLog;

        public InvigilatorForm()
        {
            Text = "CCS 3301 - Invigilator Control Center";
            Size = new Size(1060, 680);
            MinimumSize = new Size(880, 560);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(245, 247, 250);

            // Header bar
            var pnlHeader = new Panel
            {
                Dock = DockStyle.Top,
                Height = 64,
                BackColor = Color.FromArgb(25, 42, 86),
                Padding = new Padding(16, 10, 16, 10)
            };

            var lblTitle = new Label
            {
                Text = "CCS 3301 — Invigilator Control Center",
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 14F, FontStyle.Bold),
                AutoSize = true,
                Location = new Point(16, 16)
            };

            lblServerStatus = new Label
            {
                Text = $"Listening on Port {ServerPort}  |  Connected: 0",
                ForeColor = Color.FromArgb(120, 224, 143),
                Font = new Font("Segoe UI", 10.5F, FontStyle.Bold),
                AutoSize = true,
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                Location = new Point(730, 20)
            };

            pnlHeader.Controls.AddRange(new Control[] { lblTitle, lblServerStatus });

            // Action toolbar
            var pnlToolbar = new Panel
            {
                Dock = DockStyle.Top,
                Height = 56,
                BackColor = Color.White,
                Padding = new Padding(12, 10, 12, 10)
            };

            btnOpenExam = new Button
            {
                Text = "Open Mock Exam App",
                Font = new Font("Segoe UI", 9.5F, FontStyle.Bold),
                BackColor = Color.FromArgb(46, 134, 222),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Size = new Size(180, 34),
                Location = new Point(14, 11),
                Cursor = Cursors.Hand
            };
            btnOpenExam.FlatAppearance.BorderSize = 0;
            btnOpenExam.Click += BtnOpenExam_Click;

            var lblProc = new Label
            {
                Text = "Process:",
                Font = new Font("Segoe UI", 9.5F, FontStyle.Bold),
                AutoSize = true,
                Location = new Point(214, 18)
            };

            txtProcessName = new TextBox
            {
                Text = "notepad",
                Font = new Font("Segoe UI", 9.5F),
                Size = new Size(140, 26),
                Location = new Point(280, 15)
            };

            btnKillProcess = new Button
            {
                Text = "Kill Process",
                Font = new Font("Segoe UI", 9.5F, FontStyle.Bold),
                BackColor = Color.FromArgb(238, 82, 83),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Size = new Size(120, 34),
                Location = new Point(428, 11),
                Cursor = Cursors.Hand
            };
            btnKillProcess.FlatAppearance.BorderSize = 0;
            btnKillProcess.Click += BtnKillProcess_Click;

            btnExportLog = new Button
            {
                Text = "Export Audit Log",
                Font = new Font("Segoe UI", 9.5F),
                BackColor = Color.FromArgb(87, 101, 116),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Size = new Size(135, 34),
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                Location = new Point(790, 11),
                Cursor = Cursors.Hand
            };
            btnExportLog.FlatAppearance.BorderSize = 0;
            btnExportLog.Click += BtnExportLog_Click;

            btnClearLog = new Button
            {
                Text = "Clear Table",
                Font = new Font("Segoe UI", 9.5F),
                BackColor = Color.FromArgb(131, 149, 167),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Size = new Size(105, 34),
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                Location = new Point(932, 11),
                Cursor = Cursors.Hand
            };
            btnClearLog.FlatAppearance.BorderSize = 0;
            btnClearLog.Click += (_, _) => dgvEvents.Rows.Clear();

            pnlToolbar.Controls.AddRange(new Control[]
            {
                btnOpenExam, lblProc, txtProcessName, btnKillProcess, btnExportLog, btnClearLog
            });

            // Split container: top = connected candidates & scores, bottom = live event log
            var splitContainer = new SplitContainer
            {
                Dock = DockStyle.Fill,
                Orientation = Orientation.Horizontal,
                SplitterDistance = 190,
                BackColor = Color.FromArgb(223, 228, 234)
            };

            // Connected candidates grid
            dgvCandidates = CreateStyledGrid();
            dgvCandidates.MultiSelect = false;
            dgvCandidates.Columns.AddRange(new DataGridViewColumn[]
            {
                new DataGridViewTextBoxColumn { Name = "Machine", HeaderText = "Machine Name", Width = 180 },
                new DataGridViewTextBoxColumn { Name = "SysInfo", HeaderText = "User & OS", Width = 340 },
                new DataGridViewTextBoxColumn { Name = "ExamStatus", HeaderText = "Exam Status", Width = 280 },
                new DataGridViewTextBoxColumn { Name = "Score", HeaderText = "Score", AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill }
            });
            splitContainer.Panel1.Controls.Add(dgvCandidates);

            // Live events grid
            dgvEvents = CreateStyledGrid();
            dgvEvents.Columns.AddRange(new DataGridViewColumn[]
            {
                new DataGridViewTextBoxColumn { Name = "Time", HeaderText = "Time", Width = 85 },
                new DataGridViewTextBoxColumn { Name = "Event", HeaderText = "Event", Width = 105 },
                new DataGridViewTextBoxColumn { Name = "Machine", HeaderText = "Machine", Width = 160 },
                new DataGridViewTextBoxColumn { Name = "Target", HeaderText = "Target", Width = 135 },
                new DataGridViewTextBoxColumn { Name = "PID", HeaderText = "PID", Width = 75 },
                new DataGridViewTextBoxColumn { Name = "Details", HeaderText = "Details", AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill }
            });
            splitContainer.Panel2.Controls.Add(dgvEvents);

            // Add controls in reverse dock order so Fill occupies remaining space below Top panels
            Controls.Add(splitContainer);
            Controls.Add(pnlToolbar);
            Controls.Add(pnlHeader);

            Shown += (_, _) => StartTcpServer();
            FormClosing += (_, _) => listener?.Stop();
        }

        /// <summary>
        /// Creates a read-only, full-row-select DataGridView with consistent styling.
        /// </summary>
        private static DataGridView CreateStyledGrid()
        {
            var grid = new DataGridView
            {
                Dock = DockStyle.Fill,
                ReadOnly = true,
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                AllowUserToResizeRows = false,
                RowHeadersVisible = false,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                BackgroundColor = Color.White,
                BorderStyle = BorderStyle.None,
                GridColor = Color.FromArgb(230, 234, 240),
                Font = new Font("Segoe UI", 9.5F),
                ColumnHeadersHeight = 32,
                EnableHeadersVisualStyles = false
            };

            grid.ColumnHeadersDefaultCellStyle.BackColor = Color.FromArgb(44, 62, 80);
            grid.ColumnHeadersDefaultCellStyle.ForeColor = Color.White;
            grid.ColumnHeadersDefaultCellStyle.Font = new Font("Segoe UI", 9.5F, FontStyle.Bold);
            grid.DefaultCellStyle.SelectionBackColor = Color.FromArgb(214, 234, 248);
            grid.DefaultCellStyle.SelectionForeColor = Color.Black;
            return grid;
        }

        /// <summary>
        /// Starts the TCP listener on port 5000 and begins accepting candidate connections asynchronously.
        /// </summary>
        private void StartTcpServer()
        {
            listener = new TcpListener(IPAddress.Any, ServerPort);
            listener.Start();
            LogEvent("SYSTEM", "Server", "-", "-", $"Listening on port {ServerPort}. Waiting for candidates...", Color.Black);
            _ = Task.Run(() => AcceptClientsAsync(listener));
        }

        /// <summary>
        /// Continuously accepts incoming TCP connections from Candidate Agents and spawns a handler per client.
        /// </summary>
        private async Task AcceptClientsAsync(TcpListener server)
        {
            while (true)
            {
                try
                {
                    TcpClient client = await server.AcceptTcpClientAsync();
                    _ = Task.Run(() => HandleClientAsync(client));
                }
                catch
                {
                    break; // Listener stopped during form shutdown
                }
            }
        }

        /// <summary>
        /// Reads newline-delimited protocol messages (REGISTER, ALERT, STATUS, SCORE) from a candidate PC
        /// and updates the GUI tables safely on the UI thread.
        /// </summary>
        private async Task HandleClientAsync(TcpClient client)
        {
            string machineName = "Unknown";
            try
            {
                using NetworkStream stream = client.GetStream();
                using StreamReader reader = new StreamReader(stream, Encoding.UTF8);

                while (true)
                {
                    string? message = await reader.ReadLineAsync();
                    if (message == null) break;
                    if (string.IsNullOrWhiteSpace(message)) continue;

                    string[] parts = message.Split('|', 3);
                    if (parts.Length < 2) continue;

                    string msgType = parts[0];
                    machineName = parts[1];
                    string details = parts.Length == 3 ? parts[2] : "";

                    if (msgType == "REGISTER")
                    {
                        connectedClients[machineName] = client;
                        UpsertCandidateRow(machineName, details, "Connected (Idle)", "-");
                        UpdateConnectionCount();
                        LogEvent("CONNECTED", machineName, "-", "-", details, Color.FromArgb(16, 124, 65));
                    }
                    else if (msgType == "ALERT")
                    {
                        var (target, pid, summary) = ParseAlertDetails(details);
                        LogEvent("VIOLATION", machineName, target, pid, summary, Color.FromArgb(192, 57, 43));
                    }
                    else if (msgType == "STATUS")
                    {
                        UpsertCandidateRow(machineName, null, details, null);
                        LogEvent("STATUS", machineName, "MockExamApp", "-", details, Color.FromArgb(0, 120, 160));
                    }
                    else if (msgType == "SCORE")
                    {
                        UpsertCandidateRow(machineName, null, "Exam Completed", details);
                        LogEvent("SCORE", machineName, "MockExamApp", "-", $"Final Score: {details}", Color.FromArgb(39, 60, 117));
                    }
                }
            }
            catch (Exception ex)
            {
                LogEvent("DISCONN", machineName, "-", "-", ex.Message, Color.FromArgb(180, 100, 0));
            }
            finally
            {
                connectedClients.TryRemove(machineName, out _);
                UpsertCandidateRow(machineName, null, "Disconnected", null);
                UpdateConnectionCount();
                client.Close();
            }
        }

        /// <summary>
        /// Sends CMD_OPEN_EXAM to the selected candidate PC so CandidateAgent launches MockExamApp.
        /// </summary>
        private async void BtnOpenExam_Click(object? sender, EventArgs e)
        {
            string? targetMachine = GetSelectedMachineName();
            if (targetMachine == null) return;

            await SendCommandToClientAsync(targetMachine, "CMD_OPEN_EXAM", "MockExamApp", "Sent launch exam command");
        }

        /// <summary>
        /// Sends CMD_KILL for the specified process name to the selected candidate PC.
        /// </summary>
        private async void BtnKillProcess_Click(object? sender, EventArgs e)
        {
            string? targetMachine = GetSelectedMachineName();
            if (targetMachine == null) return;

            string proc = txtProcessName.Text.Trim();
            if (string.IsNullOrEmpty(proc))
            {
                MessageBox.Show("Enter a process name to kill (e.g., notepad).", "Missing Process Name", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            await SendCommandToClientAsync(targetMachine, $"CMD_KILL|{proc}", proc, "Remote kill sent");
        }

        /// <summary>
        /// Exports the persistent exam_audit_log.txt file to a user-chosen location.
        /// </summary>
        private void BtnExportLog_Click(object? sender, EventArgs e)
        {
            if (!File.Exists(LogFilePath))
            {
                MessageBox.Show("No audit log file has been generated yet.", "Export Audit Log", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            using var sfd = new SaveFileDialog
            {
                Filter = "Text Files (*.txt)|*.txt|All Files (*.*)|*.*",
                FileName = $"exam_audit_log_{DateTime.Now:yyyyMMdd_HHmmss}.txt"
            };

            if (sfd.ShowDialog() == DialogResult.OK)
            {
                lock (logLock)
                {
                    File.Copy(LogFilePath, sfd.FileName, overwrite: true);
                }
                MessageBox.Show("Audit log exported successfully.", "Export Complete", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }

        /// <summary>
        /// Returns the selected machine name from dgvCandidates, or auto-selects when only one machine is online.
        /// </summary>
        private string? GetSelectedMachineName()
        {
            if (dgvCandidates.SelectedRows.Count > 0)
            {
                return dgvCandidates.SelectedRows[0].Cells["Machine"].Value?.ToString();
            }

            if (dgvCandidates.Rows.Count == 1)
            {
                return dgvCandidates.Rows[0].Cells["Machine"].Value?.ToString();
            }

            MessageBox.Show("Select a candidate machine from the top table first.", "No Machine Selected", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return null;
        }

        /// <summary>
        /// Transmits a newline-delimited command over TCP to a specific candidate workstation.
        /// </summary>
        private async Task SendCommandToClientAsync(string machineName, string command, string targetLabel, string logDetails)
        {
            if (connectedClients.TryGetValue(machineName, out TcpClient? client))
            {
                try
                {
                    byte[] data = Encoding.UTF8.GetBytes(command + "\n");
                    await client.GetStream().WriteAsync(data, 0, data.Length);
                    LogEvent("COMMAND", machineName, targetLabel, "-", logDetails, Color.FromArgb(166, 108, 0));
                }
                catch (Exception ex)
                {
                    LogEvent("SYSTEM", machineName, targetLabel, "-", $"Command failed: {ex.Message}", Color.Red);
                }
            }
            else
            {
                MessageBox.Show($"Machine '{machineName}' is not currently connected.", "Not Connected", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        /// <summary>
        /// Inserts or updates a candidate row in the top DataGridView on the UI thread.
        /// </summary>
        private void UpsertCandidateRow(string machine, string? sysInfo, string? status, string? score)
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                BeginInvoke(() => UpsertCandidateRow(machine, sysInfo, status, score));
                return;
            }

            foreach (DataGridViewRow row in dgvCandidates.Rows)
            {
                if (string.Equals(row.Cells["Machine"].Value?.ToString(), machine, StringComparison.OrdinalIgnoreCase))
                {
                    if (sysInfo != null) row.Cells["SysInfo"].Value = sysInfo;
                    if (status != null) row.Cells["ExamStatus"].Value = status;
                    if (score != null) row.Cells["Score"].Value = score;
                    return;
                }
            }

            dgvCandidates.Rows.Add(machine, sysInfo ?? "-", status ?? "-", score ?? "-");
        }

        /// <summary>
        /// Updates the connected machine counter in the header bar.
        /// </summary>
        private void UpdateConnectionCount()
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                BeginInvoke(UpdateConnectionCount);
                return;
            }

            lblServerStatus.Text = $"Listening on Port {ServerPort}  |  Connected: {connectedClients.Count}";
        }

        /// <summary>
        /// Appends a color-coded row to the live event table and writes the entry to exam_audit_log.txt.
        /// </summary>
        private void LogEvent(string eventType, string machine, string target, string pid, string details, Color textColor)
        {
            DateTime now = DateTime.Now;
            string fileEntry = $"{now:yyyy-MM-dd HH:mm:ss} | {eventType} | {machine} | {target} | {pid} | {details}";

            lock (logLock)
            {
                File.AppendAllText(LogFilePath, fileEntry + Environment.NewLine);
            }

            if (IsDisposed) return;
            if (InvokeRequired)
            {
                BeginInvoke(() => AppendEventRow(now.ToString("HH:mm:ss"), eventType, machine, target, pid, details, textColor));
            }
            else
            {
                AppendEventRow(now.ToString("HH:mm:ss"), eventType, machine, target, pid, details, textColor);
            }
        }

        private void AppendEventRow(string time, string eventType, string machine, string target, string pid, string details, Color textColor)
        {
            int idx = dgvEvents.Rows.Add(time, eventType, machine, target, pid, details);
            dgvEvents.Rows[idx].DefaultCellStyle.ForeColor = textColor;
            dgvEvents.FirstDisplayedScrollingRowIndex = idx;
        }

        /// <summary>
        /// Extracts Target and PID from ALERT detail messages for clean tabular display.
        /// </summary>
        private static (string Target, string Pid, string Summary) ParseAlertDetails(string details)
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
    }
}
