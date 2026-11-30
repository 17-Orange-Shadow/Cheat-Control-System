/*
 * ============================================================================
 * FILE:    ExamForm.cs
 * PROJECT: Exam / HR Assessment Cheat-Control System (Mock Exam Application)
 * 
 * OVERVIEW:
 * Defines the Windows Forms UI for the mock exam, including the pre-exam
 * instruction screen, duration selector, multiple-choice questions, live
 * countdown display, and local Named Pipe IPC client calls to CandidateAgent.
 * ============================================================================
 */

using System;
using System.Drawing;
using System.IO.Pipes; // Local Named Pipe IPC client to signal CandidateAgent
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace MockExamApp
{
    public class ExamForm : Form
    {
        // Must match the Named Pipe server name hosted by CandidateAgent
        private const string PipeName = "ExamControlPipe";

        private readonly Label lblTimer;
        private readonly ComboBox cmbDuration;
        private readonly Button btnStartExam;
        private readonly Button btnSubmitExam;
        private readonly Panel pnlStart;
        private readonly Panel pnlQuestions;
        private readonly System.Windows.Forms.Timer countdownTimer;

        // Tracks the correct RadioButton for each sample question for instant grading
        private readonly RadioButton[] correctAnswers = new RadioButton[3];
        private int remainingSeconds = 30;

        public ExamForm()
        {
            // Configure main exam window properties
            Text = "CCS 3301 - Mock Exam Application";
            Size = new Size(720, 560);
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            BackColor = Color.FromArgb(245, 247, 250);

            // Top banner displaying exam title, candidate identity, and countdown clock
            var pnlHeader = new Panel
            {
                Dock = DockStyle.Top,
                Height = 76,
                BackColor = Color.FromArgb(25, 42, 86),
                Padding = new Padding(16, 12, 16, 12)
            };

            var lblTitle = new Label
            {
                Text = "CCS 3301: Systems Programming Assessment",
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 13F, FontStyle.Bold),
                AutoSize = true,
                Location = new Point(16, 12)
            };

            var lblCandidate = new Label
            {
                Text = $"Candidate: {Environment.UserName} ({Environment.MachineName})",
                ForeColor = Color.FromArgb(200, 214, 229),
                Font = new Font("Segoe UI", 9.5F),
                AutoSize = true,
                Location = new Point(16, 42)
            };

            lblTimer = new Label
            {
                Text = "Time: 00:30",
                ForeColor = Color.FromArgb(254, 202, 87),
                Font = new Font("Segoe UI", 14F, FontStyle.Bold),
                AutoSize = true,
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                Location = new Point(550, 22)
            };

            pnlHeader.Controls.AddRange(new Control[] { lblTitle, lblCandidate, lblTimer });
            Controls.Add(pnlHeader);

            // Pre-exam panel shown before the candidate clicks "Start Exam"
            pnlStart = new Panel
            {
                Location = new Point(24, 96),
                Size = new Size(656, 400),
                BackColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle
            };

            var lblInstructions = new Label
            {
                Text = "Exam Instructions:\r\n\r\n" +
                       "1. Unauthorized applications (browsers, messaging apps, editors) are blocked.\r\n" +
                       "2. Click 'Start Exam' to begin the countdown timer.\r\n" +
                       "3. When the timer expires, this exam window will close automatically.",
                Font = new Font("Segoe UI", 10.5F),
                Location = new Point(28, 32),
                Size = new Size(600, 120)
            };

            var lblDuration = new Label
            {
                Text = "Exam Duration:",
                Font = new Font("Segoe UI", 10F, FontStyle.Bold),
                AutoSize = true,
                Location = new Point(28, 175)
            };

            // Allow selecting short demo durations or longer realistic exam durations
            cmbDuration = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Font = new Font("Segoe UI", 10F),
                Location = new Point(150, 172),
                Width = 180
            };
            cmbDuration.Items.AddRange(new object[]
            {
                new DurationOption("15 seconds (Quick Demo)", 15),
                new DurationOption("30 seconds (Demo)", 30),
                new DurationOption("1 minute", 60),
                new DurationOption("5 minutes", 300),
                new DurationOption("15 minutes", 900)
            });
            cmbDuration.SelectedIndex = 1; // Default to 30 seconds
            cmbDuration.SelectedIndexChanged += (_, _) =>
            {
                if (cmbDuration.SelectedItem is DurationOption opt)
                {
                    remainingSeconds = opt.Seconds;
                    UpdateTimerLabel();
                }
            };

            btnStartExam = new Button
            {
                Text = "Start Exam",
                Font = new Font("Segoe UI", 11F, FontStyle.Bold),
                BackColor = Color.FromArgb(46, 134, 222),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Size = new Size(160, 44),
                Location = new Point(28, 230),
                Cursor = Cursors.Hand
            };
            btnStartExam.FlatAppearance.BorderSize = 0;
            btnStartExam.Click += BtnStartExam_Click;

            pnlStart.Controls.AddRange(new Control[] { lblInstructions, lblDuration, cmbDuration, btnStartExam });
            Controls.Add(pnlStart);

            // Active exam questions panel (hidden until "Start Exam" is clicked)
            pnlQuestions = new Panel
            {
                Location = new Point(24, 96),
                Size = new Size(656, 410),
                BackColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle,
                Visible = false,
                AutoScroll = true
            };

            BuildQuestions();

            btnSubmitExam = new Button
            {
                Text = "Submit Exam",
                Font = new Font("Segoe UI", 10.5F, FontStyle.Bold),
                BackColor = Color.FromArgb(16, 172, 132),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Size = new Size(150, 40),
                Location = new Point(476, 352),
                Cursor = Cursors.Hand
            };
            btnSubmitExam.FlatAppearance.BorderSize = 0;
            btnSubmitExam.Click += BtnSubmitExam_Click;
            pnlQuestions.Controls.Add(btnSubmitExam);

            Controls.Add(pnlQuestions);

            // UI countdown timer ticks every 1 second to update the display
            countdownTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            countdownTimer.Tick += CountdownTimer_Tick;
        }

        // Populates the questions panel with sample Systems Programming multiple-choice items
        private void BuildQuestions()
        {
            var q1 = CreateQuestionGroup(
                "Q1. Which Windows API function terminates a running process?",
                new[] { "CreateProcess", "TerminateProcess", "WaitForSingleObject" },
                correctIndex: 1,
                top: 14,
                out correctAnswers[0]);

            var q2 = CreateQuestionGroup(
                "Q2. Which .NET class provides thread-safe key/value storage for concurrent clients?",
                new[] { "Dictionary<K,V>", "ArrayList", "ConcurrentDictionary<K,V>" },
                correctIndex: 2,
                top: 124,
                out correctAnswers[1]);

            var q3 = CreateQuestionGroup(
                "Q3. Which TCP/IP protocol is connection-oriented and reliable?",
                new[] { "TCP", "UDP", "ICMP" },
                correctIndex: 0,
                top: 234,
                out correctAnswers[2]);

            pnlQuestions.Controls.AddRange(new Control[] { q1, q2, q3 });
        }

        // Helper to construct a GroupBox containing a question prompt and radio-button options
        private static GroupBox CreateQuestionGroup(
            string questionText,
            string[] options,
            int correctIndex,
            int top,
            out RadioButton correctRadio)
        {
            var group = new GroupBox
            {
                Text = questionText,
                Font = new Font("Segoe UI", 9.5F, FontStyle.Bold),
                Location = new Point(16, top),
                Size = new Size(616, 100)
            };

            correctRadio = null!;
            for (int i = 0; i < options.Length; i++)
            {
                var rb = new RadioButton
                {
                    Text = options[i],
                    Font = new Font("Segoe UI", 9.5F, FontStyle.Regular),
                    AutoSize = true,
                    Location = new Point(16, 26 + (i * 22))
                };
                if (i == correctIndex)
                {
                    correctRadio = rb;
                }
                group.Controls.Add(rb);
            }

            return group;
        }

        // Transitions from the instruction screen to the exam questions and starts both timers
        private async void BtnStartExam_Click(object? sender, EventArgs e)
        {
            if (cmbDuration.SelectedItem is DurationOption opt)
            {
                remainingSeconds = opt.Seconds;
            }

            pnlStart.Visible = false;
            pnlQuestions.Visible = true;
            UpdateTimerLabel();
            countdownTimer.Start();

            // Notify CandidateAgent over the Named Pipe to start the authoritative OS timer
            await NotifyAgentAsync($"START_EXAM|{remainingSeconds}");
        }

        // Stops the timer, grades the answers, notifies CandidateAgent, and closes the window
        private async void BtnSubmitExam_Click(object? sender, EventArgs e)
        {
            countdownTimer.Stop();

            int score = CalculateScore();
            await NotifyAgentAsync($"SUBMIT_EXAM|{score}/{correctAnswers.Length}");
            MessageBox.Show(
                $"Exam submitted! Score: {score}/{correctAnswers.Length}",
                "Exam Complete",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);

            Close();
        }

        // Updates the UI timer every second and auto-submits the current score when time reaches zero
        private async void CountdownTimer_Tick(object? sender, EventArgs e)
        {
            remainingSeconds--;
            UpdateTimerLabel();

            // Highlight remaining time in red during the final 10 seconds
            if (remainingSeconds <= 10)
            {
                lblTimer.ForeColor = Color.FromArgb(255, 107, 107);
            }

            if (remainingSeconds <= 0)
            {
                countdownTimer.Stop();
                int score = CalculateScore();
                await NotifyAgentAsync($"TIMEOUT_EXAM|{score}/{correctAnswers.Length}");
                Close();
            }
        }

        // Counts how many selected RadioButtons match the answer key
        private int CalculateScore()
        {
            int score = 0;
            foreach (var rb in correctAnswers)
            {
                if (rb.Checked) score++;
            }
            return score;
        }

        // Formats remaining seconds as MM:SS in the header bar
        private void UpdateTimerLabel()
        {
            int mins = Math.Max(0, remainingSeconds) / 60;
            int secs = Math.Max(0, remainingSeconds) % 60;
            lblTimer.Text = $"Time: {mins:D2}:{secs:D2}";
        }

        // Sends a short IPC control message to CandidateAgent via a local Windows Named Pipe
        private static async Task NotifyAgentAsync(string message)
        {
            try
            {
                using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
                await pipe.ConnectAsync(500); // Short timeout so UI stays responsive if agent is offline
                byte[] data = Encoding.UTF8.GetBytes(message);
                await pipe.WriteAsync(data, 0, data.Length);
                await pipe.FlushAsync();
            }
            catch
            {
                // CandidateAgent may not be running during standalone UI testing; ignore pipe errors.
            }
        }

        // Represents a selectable exam duration item in the ComboBox
        private sealed class DurationOption
        {
            public string Label { get; }
            public int Seconds { get; }

            public DurationOption(string label, int seconds)
            {
                Label = label;
                Seconds = seconds;
            }

            public override string ToString() => Label;
        }
    }
}
