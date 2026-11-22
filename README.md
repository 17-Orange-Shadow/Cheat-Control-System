Exam / HR Assessment Cheat-Control System (CCS 3301)

A client-server systems programming prototype built in C# (.NET) that enforces exam and HR assessment integrity across networked workstations. The system leverages Operating System process management APIs and full-duplex TCP Socket Interprocess Communication (IPC) to detect, terminate, and log unauthorized applications in real time.

1. System Architecture & OS Concepts

This project directly applies core Operating System and Systems Programming principles:

Process Management (System.Diagnostics.Process): The Candidate Client queries the OS kernel's active process table (Process.GetProcesses()) and invokes OS-level termination (Process.Kill(), mapping to Windows TerminateProcess) whenever a blacklisted executable is launched.

Network Interprocess Communication (System.Net.Sockets): Uses connection-oriented TCP Sockets (TcpListener and TcpClient) rather than local-only IPC (such as Named Pipes or Shared Memory) so a single invigilator workstation can monitor multiple candidate PCs across a LAN or Wi-Fi network.

Concurrency & Synchronization: The server spawns asynchronous worker tasks (Task.Run) per client and stores active socket references in a thread-safe ConcurrentDictionary to prevent race conditions during simultaneous connections/disconnections.

Persistent Audit Logging (System.IO): Automatically appends timestamped registration events, security violations, and administrative commands to exam_audit_log.txt.

2. How to Set Up and Run the Code

Prerequisites

Operating System: Windows 10 or Windows 11 (required for Windows process inspection and termination).

.NET SDK: .NET 6.0, 7.0, or 8.0+ installed (verify by running dotnet --version in a terminal).

IDE (Optional): Visual Studio 2022 or Visual Studio Code with the C# Dev Kit extension.

Option A: Running via Command Line (.NET CLI) — Recommended

Create the Solution and Projects:
Open PowerShell or Command Prompt in your project directory and run:

dotnet new sln -n ExamCheatControl
dotnet new console -n InvigilatorServer
dotnet new console -n CandidateAgent
dotnet sln add InvigilatorServer CandidateAgent


Add the Source Code:

Replace the contents of InvigilatorServer/Program.cs with the Invigilator Server code (ServerProgram.cs).

Replace the contents of CandidateAgent/Program.cs with the Candidate Client Agent code (ClientProgram.cs).

Start the Invigilator Server (Terminal 1):
The server must be started first so it is listening on TCP port 5000:

cd InvigilatorServer
dotnet run


Expected Output:

2026-11-22 22:30:00 - [SYSTEM] Invigilator Server started on port 5000. Waiting for candidates...
Commands: LIST | KILL <MachineName> <ProcessName> | EXIT


Start the Candidate Client Agent (Terminal 2):
Open a second terminal window and launch the client agent (configured to connect to 127.0.0.1 by default):

cd CandidateAgent
dotnet run


Expected Output:

Starting Exam Proctor Agent on DESKTOP-XYZ...
Connected to Invigilator Server. Monitoring active...


Option B: Running via Visual Studio 2022

Open ExamCheatControl.sln in Visual Studio 2022.

Right-click the Solution in Solution Explorer and select Configure Startup Projects....

Select Multiple startup projects, and set the Action for both InvigilatorServer and CandidateAgent to Start (ensure InvigilatorServer is listed above CandidateAgent).

Press F5 (or click Start) to launch both console windows simultaneously.

Testing the System During Your Demo

Automatic Blacklist Termination: With both programs running, open Notepad (notepad.exe) or Calculator (calc.exe). Within 2 seconds, the Candidate Agent will forcibly close the application and send a red [VIOLATION] alert to the Invigilator Server console.

Verify Connected Machines: In the InvigilatorServer terminal, type:

LIST


Remote Process Termination: Open an allowed app (e.g., mspaint.exe) on the candidate PC, then remotely kill it from the InvigilatorServer terminal using the candidate's machine name shown in LIST:

KILL DESKTOP-XYZ mspaint


Inspect the Audit Log: Open InvigilatorServer/exam_audit_log.txt (or bin/Debug/net8.0/exam_audit_log.txt) to verify that all connections, violations, and remote commands were recorded with timestamps.

Running Across Two Laptops (LAN / Hotspot Demo)

Connect both laptops to the same Wi-Fi network or mobile hotspot.

On the Server laptop, run ipconfig in Command Prompt and note its IPv4 Address (e.g., 192.168.43.10).

On the Candidate laptop, open CandidateAgent/Program.cs and update:

string serverIp = "192.168.43.10"; // Replace with Server laptop's IPv4 address


If Windows Defender Firewall prompts you when starting InvigilatorServer, check Private networks and click Allow access so incoming connections on port 5000 are permitted.

Troubleshooting

Connection error: No connection could be made because the target machine actively refused it: Ensure InvigilatorServer is running before starting CandidateAgent, and confirm both use port 5000.

Access is denied when killing a process: Some applications run with elevated Administrator privileges. Run both terminals/Visual Studio As Administrator if testing against elevated processes.

3. Group of 3: Role Division & Upgrade Roadmap

To elevate this starter prototype into a polished final submission, divide the work across your three group members:

Member 1: Server GUI & Reporting Lead (Windows Forms Upgrade)

Upgrade Task: Convert InvigilatorServer from a Console App into a Windows Forms Desktop Dashboard.

Features to Add:

A ListBox or DataGridView displaying online candidate machines, usernames, and OS versions.

A color-coded RichTextBox for live violation alerts.

Point-and-click buttons for "Kill Selected Process", "Broadcast Warning", and "Export Audit Report".

Member 2: Client OS & Hardware Sensor Lead

Upgrade Task: Expand CandidateAgent beyond process polling to monitor peripheral devices and system state.

Features to Add:

USB Storage Detection: Poll DriveInfo.GetDrives() and trigger an alert if a candidate inserts a removable flash drive (DriveType.Removable) during the test.

Clipboard Sanitization: Periodically clear the system clipboard (Clipboard.Clear()) so candidates cannot paste pre-copied notes.

Heartbeat / Tamper Detection: Send a periodic PING message every 5 seconds so the server immediately flags if a candidate disconnects their network cable or kills the agent.

Member 3: Systems Architecture, Testing & Presentation Lead

Upgrade Task: Stress-test the client-server protocol, handle edge cases (e.g., server restarts, auto-reconnect loops on the client), and lead the presentation + extension recommendations.

4. Recommended System Extensions (Requirement #4)

During your presentation, highlight these architectural limitations of a user-mode C# prototype and recommend the following production upgrades:

Tamper-Proofing via Windows Services & Kernel Drivers:

Current Limitation: Because CandidateAgent runs as a standard user-mode console process, a technically savvy candidate could open Task Manager and terminate the agent itself.

Recommended Change: Deploy the agent as a background Windows Service running under the NT AUTHORITY\SYSTEM account with restricted ACL permissions, paired with a kernel-mode mini-filter driver to block termination attempts.

Low-Level Keyboard & Window Hooks (user32.dll):

Recommended Change: Use P/Invoke (SetWindowsHookEx) to intercept and block OS shortcut keys such as Alt+Tab, Windows Key, Ctrl+Shift+Esc, and PrintScreen to lock the workstation into a secure kiosk mode.

Encrypted Communication (SslStream / TLS):

Current Limitation: Raw TCP sockets transmit messages in plaintext UTF-8, which could be sniffed or spoofed on an unsecured campus network.

Recommended Change: Wrap NetworkStream in SslStream using X.509 certificates to ensure confidentiality and mutual authentication between agents and the invigilator server.

Centralized Database Persistence:

Recommended Change: Replace flat .txt log files with an embedded SQLite or SQL Server database to support multi-exam filtering, candidate analytics, and tamper-evident hash chaining of audit records.

5. Step-by-Step Class Presentation Guide (10–12 Minutes)

Problem Statement & Case Study Context (2 mins — Member 3):

Explain the challenge of remote/computer-lab assessments and why OS-level enforcement is more reliable than browser-only plugins.

Systems Programming Architecture (3 mins — Member 2):

Walk through the architecture diagram: how CandidateAgent interacts with the Windows Kernel (Process.GetProcesses(), Process.Kill()) and communicates over TCP Sockets (port 5000).

Live Demonstration (4 mins — Member 1 & Member 2):

Launch the Server Dashboard and Candidate Agent.

Show the live registration of the candidate's machine name and OS version.

Open Notepad/Chrome (and insert a USB drive if upgraded) to show real-time process termination and server alerts.

Demonstrate an admin-initiated remote KILL command from the server.

Limitations & Recommended Extensions (3 mins — Member 3):

Present the security improvements (Windows Service deployment, TLS encryption, Win32 keyboard hooks) to satisfy Requirement #4.
