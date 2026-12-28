using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace CircuitSuperExpand.StandaloneRuntime
{
    public sealed partial class StandalonePlugin
    {
        private const int UserObjectName = 2;
        private bool benchmarkWindowVerified;

        public static bool IsBenchmarkWindowNonActivating() => instance?.benchmarkWindowVerified == true;

        private void ApplyBenchmarkWindow()
        {
            string expected = "CSEBenchmark-" + context.runId;
            var desktop = GetThreadDesktop(GetCurrentThreadId());
            var name = new StringBuilder(128);
            if (context.aiBenchmarkDesktop != expected || desktop == IntPtr.Zero
                || !GetUserObjectInformation(desktop, UserObjectName, name, name.Capacity * sizeof(char), out _)
                || name.ToString() != expected)
                throw new InvalidOperationException("The muted benchmark did not inherit its inactive Windows desktop.");

            // The launcher creates the named desktop without switch access.
            // Unity's windows cannot become foreground on the player's desktop.
            benchmarkWindowVerified = true;
            WriteAdmissionFile(Path.Combine(evidence, "benchmark-window.json"), new { isolatedDesktop = true, desktop = expected });
        }

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("user32.dll")]
        private static extern IntPtr GetThreadDesktop(uint thread);

        [DllImport("user32.dll", EntryPoint = "GetUserObjectInformationW", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder value, int length, out int needed);
    }
}
