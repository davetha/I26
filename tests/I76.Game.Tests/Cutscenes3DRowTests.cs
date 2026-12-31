using I76.Game.Shell;
using Xunit;

namespace I76.Game.Tests;

public class Cutscenes3DRowTests
{
    [Fact]
    public void TheyAreOnByDefault() => Assert.True(new ShellSettings().Cutscenes3D);

    [Fact]
    public void TheRowLabelMatches() => Assert.Equal("3D Cutscenes", PlayOptionsScreen.Cutscenes3DRow);
}
