# Exam / HR Assessment Cheat-Control System (CCS 3301)

A client-server Systems Programming prototype built in **C# (.NET 10)** for **Windows 10 / Windows 11** that enforces exam and HR assessment integrity across networked workstations. The system combines Operating System process management, local Named Pipe IPC, full-duplex TCP Socket communication, and a Windows Forms mock exam client to detect, terminate, and log unauthorized applications in real time.

---

## 1. System Architecture & OS Concepts

| Component | Project | Role |
| :--- | :--- | :--- |
| **Invigilator Server** | `InvigilatorServer` | Central monitoring console (`net10.0`) that accepts TCP connections from candidate PCs, logs violations and exam lifecycle events, and dispatches remote kill commands. |
| **Candidate Agent** | `CandidateAgent` | Background proctor agent (`net10.0`) that polls the OS process table, terminates blacklisted apps, enforces the exam timer, and communicates with both `InvigilatorServer` and `MockExamApp`. |
| **Mock Exam App** | `MockExamApp` | Lightweight **Windows Forms** (`net10.0-windows`) exam client with a **Start Exam** button, duration selector, sample questions, live countdown clock, and automatic submission/termination. |

### Core Systems Programming Principles Demonstrated
- **Process Management (`System.Diagnostics.Process`)**: `CandidateAgent` queries the Windows kernel's active process table (`Process.GetProcesses()`) and invokes OS-level termination (`Process.Kill()`, mapping to Win32 `TerminateProcess`) whenever a blacklisted executable is launched or when the exam timer expires.
- **Win32 Clipboard Sanitization (`user32.dll` P/Invoke)**: `CandidateAgent` inspects the Windows clipboard using `CountClipboardFormats()`, `OpenClipboard()`, `EmptyClipboard()`, and `CloseClipboard()` every 2 seconds, clearing any copied content and reporting a `[VIOLATION]` to `InvigilatorServer` to prevent copy-pasting.
- **Win32 Low-Level Keyboard & Mouse Hooks (`SetWindowsHookEx`)**: `CandidateAgent` installs global `WH_KEYBOARD_LL` and `WH_MOUSE_LL` hooks on a dedicated Win32 message-pump thread to block `Ctrl+C`, `Ctrl+A`, `Ctrl+X`, `Ctrl+V`, `Ctrl+Insert`, right-click context menus, and mouse/touchpad drag-selection before text can be highlighted or copied.
- **Network IPC (`System.Net.Sockets`)**: Uses connection-oriented TCP sockets (`TcpListener` and `TcpClient`) on port `5000` so a single invigilator workstation can monitor multiple candidate PCs across a LAN or Wi-Fi network.
- **Local IPC (`System.IO.Pipes`)**: Uses a Windows Named Pipe (`ExamControlPipe`) between `MockExamApp` (`NamedPipeClientStream`) and `CandidateAgent` (`NamedPipeServerStream`) to signal `START_EXAM|<seconds>` and `SUBMIT_EXAM|<score>` events without exposing extra network ports.
- **Concurrency & Synchronization**:
  - `InvigilatorServer` spawns asynchronous worker tasks (`Task.Run`) per client and stores active socket references in a thread-safe `ConcurrentDictionary<string, TcpClient>`.
  - `CandidateAgent` uses `SemaphoreSlim` (`SendLock`) to synchronize concurrent TCP writes and `CancellationTokenSource` to manage the exam countdown timer safely.
- **Persistent Audit Logging (`System.IO`)**: `InvigilatorServer` appends timestamped registration events, security violations (`[VIOLATION]`), exam lifecycle updates (`[STATUS]`), and administrative commands to `exam_audit_log.txt`.

---

## 2. Prerequisites

- **Operating System**: Windows 10 or Windows 11 (required for Win32 process inspection, Windows Forms UI, and `TerminateProcess`).
- **.NET SDK**: [.NET 10.0 SDK](https://dotnet.microsoft.com/download) (verify with `dotnet --version`).
- **IDE (Optional)**: Visual Studio 2022/2026 or Visual Studio Code with the C# Dev Kit extension.

---

## 3. How to Build & Run

Open three PowerShell or Command Prompt windows in the repository root.

### Step 1: Start the Invigilator Server (Terminal 1)
The server must be started first so it is listening on TCP port `5000`:

```powershell
cd InvigilatorServer
dotnet run
```

Expected output:
```text
2026-11-29 22:30:00 - [SYSTEM] Invigilator Server started on port 5000. Waiting for candidates...
Commands: LIST | KILL <MachineName> <ProcessName> | EXIT
```

### Step 2: Start the Candidate Agent (Terminal 2)
```powershell
cd CandidateAgent
dotnet run
```

Expected output:
```text
Starting Exam Proctor Agent on DESKTOP-XYZ...
Connected to Invigilator Server. Monitoring active...
```

### Step 3: Launch the Mock Exam App (Terminal 3)
```powershell
cd MockExamApp
dotnet run
```

1. Select an exam duration (e.g., `15 seconds (Quick Demo)` or `1 minute`).
2. Click **Start Exam** to reveal the questions and start the countdown timer.
3. `MockExamApp` notifies `CandidateAgent` via `ExamControlPipe`, which logs `[STATUS]` on `InvigilatorServer`.
4. When the timer reaches `00:00`, `CandidateAgent` automatically closes `MockExamApp` via `Process.Kill()` and reports the expiration to `InvigilatorServer`.

---

## 4. Testing & Demo Scenarios

1. **Automatic Blacklist Termination**:
   With `InvigilatorServer` and `CandidateAgent` running, open Notepad (`notepad.exe`) or Calculator (`calc.exe`). Within 2 seconds, `CandidateAgent` terminates the process and sends a red `[VIOLATION]` alert to `InvigilatorServer`.
2. **Clipboard Sanitization (Anti-Copy-Paste)**:
   Copy any text (`Ctrl+C`) on the candidate PC. Within 2 seconds, `CandidateAgent` clears the Windows clipboard via `user32.dll` (`EmptyClipboard`) and sends a red `[VIOLATION]` alert to `InvigilatorServer`.
3. **Exam Timer Auto-Close**:
   Launch `MockExamApp`, choose `15 seconds (Quick Demo)`, and click **Start Exam**. After 15 seconds, `CandidateAgent` forcibly closes `MockExamApp` and logs a cyan `[STATUS]` event on the server.
4. **List Connected Machines**:
   In the `InvigilatorServer` terminal, run:
   ```text
   LIST
   ```
5. **Remote Process Termination**:
   Open an allowed application (e.g., `mspaint.exe`) on the candidate PC, then remotely terminate it from `InvigilatorServer`:
   ```text
   KILL DESKTOP-XYZ mspaint
   ```
6. **Inspect the Audit Log**:
   Open `InvigilatorServer/exam_audit_log.txt` (or `InvigilatorServer/bin/Debug/net10.0/exam_audit_log.txt`) to verify that all connections, violations, exam lifecycle events, and remote commands are recorded with timestamps.

---

## 5. Running Across Two Laptops (LAN / Hotspot Demo)

1. Connect both Windows laptops to the same Wi-Fi network or mobile hotspot.
2. On the **Server** laptop, run `ipconfig` and note its IPv4 address (e.g., `192.168.43.10`).
3. On the **Candidate** laptop, open `CandidateAgent/Program.cs` and update `serverIp`:
   ```csharp
   string serverIp = "192.168.43.10"; // Replace with Server laptop's IPv4 address
   ```
4. If Windows Defender Firewall prompts when starting `InvigilatorServer`, check **Private networks** and click **Allow access** so incoming connections on port `5000` are permitted.

---

## 6. Troubleshooting

- **`No connection could be made because the target machine actively refused it`**: Ensure `InvigilatorServer` is running before starting `CandidateAgent`, and confirm both use port `5000`.
- **`Access is denied` when killing a process**: Some applications run with elevated Administrator privileges. Run your terminals or Visual Studio **As Administrator** if testing against elevated processes.
- **Exam timer does not close `MockExamApp` remotely**: Ensure `CandidateAgent` is running on the same machine as `MockExamApp` so the `ExamControlPipe` Named Pipe connection succeeds.

---

## 7. Group of 3: Role Division & Upgrade Roadmap

| Role | Focus Area | Planned Upgrades |
| :--- | :--- | :--- |
| **Member 1** | Server GUI & Reporting Lead | Convert `InvigilatorServer` into a Windows Forms dashboard with a `DataGridView` of online machines, color-coded `RichTextBox` alerts, and buttons for **Kill Selected Process**, **Broadcast Warning**, and **Export Audit Report**. |
| **Member 2** | Client OS & Hardware Sensor Lead | Add USB storage detection (`DriveInfo.GetDrives()`) and a 5-second `PING` heartbeat for tamper detection. |
| **Member 3** | Systems Architecture & Testing Lead | Stress-test the client-server protocol, add auto-reconnect loops on `CandidateAgent`, and lead the presentation and security recommendations. |

---

## 8. Recommended Production Extensions

1. **Tamper-Proofing via Windows Services & Kernel Drivers**: Deploy `CandidateAgent` as a background Windows Service under `NT AUTHORITY\SYSTEM` with restricted ACLs and a kernel-mode mini-filter driver so candidates cannot terminate it via Task Manager.
2. **Low-Level Keyboard & Window Hooks (`user32.dll`)**: Use Win32 P/Invoke (`SetWindowsHookEx`) to intercept `Alt+Tab`, `Windows Key`, `Ctrl+Shift+Esc`, and `PrintScreen` for kiosk-mode lockdown.
3. **Encrypted Communication (`SslStream` / TLS)**: Wrap `NetworkStream` in `SslStream` with X.509 certificates to prevent eavesdropping or spoofing on campus networks.
4. **Centralized Database Persistence**: Replace flat `.txt` log files with SQLite or SQL Server to support multi-exam filtering, analytics, and tamper-evident hash chaining.
