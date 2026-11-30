/*
 * ============================================================================
 * PROJECT: Exam / HR Assessment Cheat-Control System (Invigilator Server)
 * COURSE:  CCS 3301 - Systems Programming
 * 
 * OVERVIEW:
 * Entry point for the Invigilator Server Windows Forms GUI dashboard.
 * Launches InvigilatorForm on an STA thread to host the TCP socket server,
 * display connected candidates and scores, launch MockExamApp remotely,
 * and log real-time security violations.
 * ============================================================================
 */

using System;
using System.Windows.Forms;

namespace InvigilatorServer
{
    internal static class Program
    {
        // STA (Single-Threaded Apartment) is required for Windows Forms UI components
        [STAThread]
        static void Main()
        {
            ApplicationConfiguration.Initialize();
            Application.Run(new InvigilatorForm());
        }
    }
}
