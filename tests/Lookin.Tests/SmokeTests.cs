using Lookin.Core.Models;
using Xunit;

namespace Lookin.Tests;

public class SmokeTests
{
    [Fact]
    public void ByteFormatter_FormatsExpectedUnits()
    {
        Assert.Equal("512 B", ByteFormatter.Format(512));
        Assert.Contains("GB", ByteFormatter.Format(2L * 1024 * 1024 * 1024));
    }
}
