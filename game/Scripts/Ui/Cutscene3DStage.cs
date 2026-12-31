using Godot;
using I76.Formats.Video;

namespace I76.Game.Ui;

/// <summary>
/// 3D Cutscenes: a movie's pictures as flat-coloured polygons (<see cref="CutsceneTracer"/>) drawn by the engine at the window's size, instead of
/// the 640x480 pixels: one mesh, exchanged as each picture comes due. The polygons lie in one plane, seen square on by the movie's own camera.
/// </summary>
public sealed partial class Cutscene3DStage : Node
{
    /// <summary>A picture ready for the mesh, made on the tracing thread.</summary>
    public sealed record Facets(Vector3[] Points, Color[] Colors, int[] Indices);

    private readonly SubViewport _viewport;
    private readonly ArrayMesh _mesh = new();
    private readonly StandardMaterial3D _material = new()
    {
        ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, VertexColorUseAsAlbedo = true, VertexColorIsSrgb = true,
        CullMode = BaseMaterial3D.CullModeEnum.Disabled, NoDepthTest = true,   // drawn in the mesh's order: a facet inside another comes after it
    };

    public ViewportTexture Texture => _viewport.GetTexture();

    public Cutscene3DStage(int width, int height, bool faithful, Vector2I window)
    {
        Name = "Cutscene3DStage";
        float fit = faithful ? 1 : Math.Clamp(Math.Min(window.X / (float)width, window.Y / (float)height), 1f, 4f);
        _viewport = new SubViewport
        {
            Size = new Vector2I(Mathf.RoundToInt(width * fit), Mathf.RoundToInt(height * fit)), OwnWorld3D = true, GuiDisableInput = true,
            RenderTargetUpdateMode = SubViewport.UpdateMode.Always, Msaa3D = faithful ? Viewport.Msaa.Disabled : Viewport.Msaa.Msaa4X,
        };
        AddChild(_viewport);
        _viewport.AddChild(new WorldEnvironment { Environment = new Godot.Environment
        {
            BackgroundMode = Godot.Environment.BGMode.Color, BackgroundColor = Colors.Black,
            AmbientLightSource = Godot.Environment.AmbientSource.Disabled, TonemapMode = Godot.Environment.ToneMapper.Linear,
        } });
        _viewport.AddChild(new Camera3D { Projection = Camera3D.ProjectionType.Orthogonal, Size = height, Near = 1, Far = 20, Position = new Vector3(width / 2f, -height / 2f, 10), Current = true });
        _viewport.AddChild(new MeshInstance3D { Mesh = _mesh, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
    }

    public static Facets Prepare(FacetMesh m)
    {
        const float s = 1f / FacetMesh.Scale;
        var points = new Vector3[m.Xy.Length / 2]; var colors = new Color[points.Length];
        for (int i = 0; i < points.Length; i++)
        {
            points[i] = new Vector3(m.Xy[i * 2] * s, -m.Xy[i * 2 + 1] * s, 0);
            colors[i] = Color.Color8(m.Rgb[i * 3], m.Rgb[i * 3 + 1], m.Rgb[i * 3 + 2]);
        }
        return new Facets(points, colors, m.Indices);
    }

    public void Show(Facets f)
    {
        _mesh.ClearSurfaces();
        if (f.Indices.Length == 0) return;
        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = f.Points;
        arrays[(int)Mesh.ArrayType.Color] = f.Colors;
        arrays[(int)Mesh.ArrayType.Index] = f.Indices;
        I76.Game.MeshArrays.AddSurfaceArrays(_mesh, Mesh.PrimitiveType.Triangles, arrays);
        _mesh.SurfaceSetMaterial(0, _material);
    }

    /// <summary>The movie goes on as pixels: nothing more is drawn here.</summary>
    public void Stop() => _viewport.RenderTargetUpdateMode = SubViewport.UpdateMode.Disabled;
}
