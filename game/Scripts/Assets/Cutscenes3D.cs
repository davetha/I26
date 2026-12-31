namespace I76.Game.Assets;

/// <summary>Whether movies are drawn as polygons traced from the player's own movie files as they play (<see cref="Ui.Cutscene3DStage"/>).</summary>
public static class Cutscenes3D
{
    /// <summary>The player's switch (ShellSettings.Cutscenes3D): movies started after a change follow it.</summary>
    public static bool Enabled { get; set; } = true;

    /// <summary>I76_3D_CUTSCENES=0 forces it off, =1 on; unset follows <see cref="Enabled"/>.</summary>
    public static bool Active => System.Environment.GetEnvironmentVariable("I76_3D_CUTSCENES") switch { "0" => false, "1" => true, _ => Enabled };
}
