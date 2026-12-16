using Vivre.Core.Remoting;
using Xunit;

namespace Vivre.Core.Tests.Remoting;

public class StdRegProvReaderTests
{
    [Theory]
    [InlineData(0u, true)]    // key present
    [InlineData(2u, false)]   // ERROR_FILE_NOT_FOUND: settled absent
    [InlineData(5u, null)]    // access denied: unknown, never "absent"
    [InlineData(1u, null)]
    [InlineData(87u, null)]
    [InlineData(null, null)]  // missing/unconvertible ReturnValue
    public void Key_presence_is_three_way(uint? rv, bool? expected) =>
        Assert.Equal(expected, StdRegProvReader.KeyPresence(rv));
}
