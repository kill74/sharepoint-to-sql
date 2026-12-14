using FluentAssertions;
using SPO2SQL.SqlServer;
using Xunit;

namespace SPO2SQL.Core.Tests;

public class ToPascalCaseTests
{
    [Theory]
    // Literal X0020-like text is preserved (old blind replacements mangled it).
    [InlineData("BOX 0020", false, "BOX0020")]
    [InlineData("AX0020B", false, "AX0020B")]
    [InlineData("x003a", false, "X003a")]
    // SharePoint _xHHHH_ escapes decode (either case), then sanitize.
    [InlineData("My_x0020_List", false, "MyList")]
    [InlineData("My_X003A_Field", false, "MyField")]
    [InlineData("_x0020_", false, "")]
    [InlineData("---", false, "")]
    [InlineData("", false, "")]
    [InlineData("hello world", false, "HelloWorld")]
    [InlineData("Approval Status", false, "ApprovalStatus")]
    public void ToPascalCase_MapsNamesAndDecodesSharePointEscapes(string text, bool internalName, string expected)
    {
        SQLInteraction.ToPascalCase(text, internalName).Should().Be(expected);
    }
}
