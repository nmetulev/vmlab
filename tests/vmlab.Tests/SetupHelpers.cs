using System.Runtime.InteropServices;
using Xunit;

namespace Vmlab.Tests;

public class SetupHelpers
{
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern nint CommandLineToArgvW(string cmd, out int argc);
    [DllImport("kernel32.dll")] static extern nint LocalFree(nint p);

    // How a Windows program reads its command line back into arguments.
    static string[] Parse(string line)
    {
        var p = CommandLineToArgvW("x.exe " + line, out var n);
        try { return Enumerable.Range(1, n - 1).Select(i => Marshal.PtrToStringUni(Marshal.ReadIntPtr(p, i * IntPtr.Size))!).ToArray(); }
        finally { LocalFree(p); }
    }

    [Theory]
    [InlineData(@"C:\images\")]
    [InlineData(@"C:\My Images\win.iso")]
    [InlineData(@"C:\My Images\")]
    [InlineData(@"say ""hi""")]
    [InlineData(@"a\\""b")]
    [InlineData("")]
    [InlineData("plain")]
    public void QuotedArgumentsComeBackUnchanged(string arg)
    {
        Assert.Equal([arg, "next"], Parse(Setup.Quote(arg) + " next"));
    }

    [Fact]
    public void PathGetsTheFolderOnce()
    {
        const string dir = @"C:\Program Files\vmlab";
        Assert.Equal(@"%SystemRoot%\system32;C:\Program Files\vmlab", Setup.WithDir(@"%SystemRoot%\system32;", dir));
        Assert.Equal(@"%SystemRoot%;C:\Program Files\vmlab\", Setup.WithDir(@"%SystemRoot%;C:\Program Files\vmlab\", dir));
        Assert.Equal(@"%SystemRoot%;C:\x", Setup.WithoutDir(@"%SystemRoot%;C:\Program Files\vmlab;C:\x", dir));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(3010, true)]
    [InlineData(1, false)]
    [InlineData(50, false)]
    public void DismSuccessAcceptsZeroAndRebootRequired(int code, bool expected) =>
        Assert.Equal(expected, Setup.IsDismSuccessExitCode(code));
}
