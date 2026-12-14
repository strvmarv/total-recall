// src/TotalRecall.Server/ShutdownExit.cs
//
// #226. Returning from Main runs the C++ static destructors of the native libraries while other threads keep running.
// A thread inside ONNX Runtime then dies with SIGSEGV. ServerCompositionHandles.Dispose waits for such work; when the
// wait runs out (a model load or an embed cannot be interrupted) the process is ended here instead, without the
// destructors: _exit on Unix, TerminateProcess on Windows. That is safe for the data: every write is a SQLite
// transaction, which a killed process leaves either committed or rolled back, and the re-index, the archive and git
// sync resume from what was committed.

using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace TotalRecall.Server;

/// <summary>Ends the process when background work outlived <see cref="ServerCompositionHandles.Dispose"/>'s wait.</summary>
public static class ShutdownExit
{
    /// <summary>
    /// Does nothing when the background work stopped. Otherwise flushes the standard streams and ends the process
    /// with <paramref name="exitCode"/>; it does not return.
    /// </summary>
    public static void IfBackgroundWorkStillRunning(ServerCompositionHandles handles, int exitCode) =>
        IfBackgroundWorkStillRunning(handles, exitCode, Terminate);

    internal static void IfBackgroundWorkStillRunning(
        ServerCompositionHandles handles, int exitCode, Action<int> terminate)
    {
        ArgumentNullException.ThrowIfNull(handles);
        if (!handles.BackgroundWorkStillRunning)
            return;

        try
        {
            Console.Error.WriteLine(
                "[total-recall] background work did not stop in time; exiting without native cleanup");
            Console.Out.Flush();
            Console.Error.Flush();
        }
        catch
        {
            // the streams are gone: end the process all the same
        }
        terminate(exitCode);
    }

    private static void Terminate(int exitCode)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                TerminateProcess(GetCurrentProcess(), (uint)exitCode);
            }
            else
            {
                var exit = NativeLibrary.GetExport(NativeLibrary.GetMainProgramHandle(), "_exit");
                Marshal.GetDelegateForFunctionPointer<ExitFunction>(exit)(exitCode);
            }
        }
        catch
        {
            // Environment.Exit would run the destructors; a kill does not.
            Process.GetCurrentProcess().Kill();
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ExitFunction(int status);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(IntPtr process, uint exitCode);
}
