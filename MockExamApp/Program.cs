/*
 * ============================================================================
 * PROJECT: Exam / HR Assessment Cheat-Control System (Mock Exam Application)
 * COURSE:  CCS 3301 - Systems Programming
 * 
 * OVERVIEW:
 * Windows Forms desktop application simulating an exam client. Candidates
 * select an exam duration and click "Start Exam" to begin the assessment.
 * Upon starting, it notifies the local CandidateAgent over a Windows Named Pipe
 * so the proctor agent can enforce the authoritative exam timer and close the
 * application automatically when time expires.
 * ============================================================================
 */

using System;
using System.Windows.Forms;

namespace MockExamApp
{
    internal static class Program
    {
        // STA (Single-Threaded Apartment) is required by Win32/Windows Forms UI components
        [STAThread]
        static void Main()
        {
            ApplicationConfiguration.Initialize();
            Application.Run(new ExamForm());
        }
    }
}
