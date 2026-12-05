using Vmlab;
using Xunit;

namespace Vmlab.Tests;

public class ZipNames
{
    [Theory]
    [InlineData("a.txt", "a.txt")]
    [InlineData("sub/b.txt", @"sub\b.txt")]
    [InlineData(@"sub\deeper\", @"sub\deeper")]
    [InlineData("my [1] file.log", "my [1] file.log")]
    public void PlainRelativeNamesAreKept(string name, string expected) => Assert.Equal(expected, UserFiles.SafeEntryPath(name));

    [Theory]
    [InlineData("")]
    [InlineData(@"..\pwned.txt")]
    [InlineData("../../pwned.txt")]
    [InlineData(@"a\..\..\pwned.txt")]
    [InlineData(@"\Windows\pwned.txt")]
    [InlineData("/etc/pwned")]
    [InlineData(@"C:\Windows\pwned.txt")]
    [InlineData("C:pwned.txt")]
    [InlineData(@"\\server\share\x")]
    [InlineData(@"a\\b")]
    [InlineData(@".\a")]
    [InlineData("file.txt:stream")]
    [InlineData("trailing.")]
    [InlineData("trailing ")]
    [InlineData("NUL")]
    [InlineData(@"sub\con.txt")]
    [InlineData("a*b")]
    public void UnsafeNamesAreRejected(string name) => Assert.Null(UserFiles.SafeEntryPath(name));
}
