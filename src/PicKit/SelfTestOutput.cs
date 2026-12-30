using System.Runtime.InteropServices;

namespace PicKit;

/// <summary>Prints the self-test's line. A Windows app has no console of its own to print to.</summary>
internal static class SelfTestOutput
{
    private const int StandardOutput = -11;
    private const int ParentProcess = -1;

    public static void Write(string line)
    {
        // Sent to a file or a pipe, it's already connected. Otherwise borrow the console it was typed in.
        if (GetStdHandle(StandardOutput) is 0 or -1)
        {
            AttachConsole(ParentProcess);
        }

        Console.WriteLine(line);
        Console.Out.Flush();
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetStdHandle(int handle);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachConsole(int processId);
}
