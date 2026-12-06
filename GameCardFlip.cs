using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace Somnium;

public sealed class GameCardFlip : Grid
{
    private const double Thickness = 0.022;
    private static readonly MeshGeometry3D BackMesh = CoverFlow.CreateQuad(new(0.5, 0.5, -Thickness),
        new(0.5, -0.5, -Thickness), new(-0.5, -0.5, -Thickness), new(-0.5, 0.5, -Thickness));
    private static readonly MeshGeometry3D SideMesh = CoverFlow.CreateQuad(new(0.5, 0.5, 0), new(0.5, -0.5, 0),
        new(0.5, -0.5, -Thickness), new(0.5, 0.5, -Thickness));
    private static readonly Material SideMaterial = CreateSideMaterial();
    private readonly GeometryModel3D _front = new() { Geometry = CoverFlow.CardMesh };
    private readonly GeometryModel3D _back = new() { Geometry = BackMesh };
    private readonly MatrixTransform3D _pose = new();
    private ImageSource? _backImage;
    private Material? _backMaterial;

    public GameCardFlip()
    {
        var faces = new Model3DGroup { Transform = _pose };
        faces.Children.Add(new GeometryModel3D(SideMesh, SideMaterial));
        faces.Children.Add(_front);
        faces.Children.Add(_back);
        Children.Add(CoverFlow.CreateViewport(faces));
    }

    internal void SetFaces(Material front, ImageSource reverse)
    {
        _front.Material = front;
        if (_backImage != reverse)
        {
            _backImage = reverse;
            _backMaterial = CoverFlow.MaterialFor(reverse);
        }
        _back.Material = _backMaterial;
    }

    internal void ClearFaces()
    {
        _front.Material = null;
        _back.Material = null;
    }

    internal void SetPose(Size viewport, Rect front, Rect back, double progress)
    {
        if (viewport.Width <= 0 || viewport.Height <= 0)
            return;

        double units = CoverFlow.CameraSpan / viewport.Width;
        // Keep most of the extra width hidden until the card is nearly edge-on.
        double expansion = progress * progress * (2 - progress);
        double width = Interpolate(front.Width, back.Width, expansion) * units;
        double height = Interpolate(front.Height, back.Height, progress) * units;
        double center = Interpolate(front.Top + front.Height / 2, back.Top + back.Height / 2, progress);
        double angle = progress * Math.PI;
        double sine = Math.Sin(angle);
        double cosine = Math.Cos(angle);
        _pose.Matrix = new Matrix3D(width * cosine, 0, width * 0.68 * sine, 0, 0, height, 0, 0,
            -sine, 0, cosine, 0, 0, (viewport.Height / 2 - center) * units, -Thickness * progress, 1);
    }

    internal Geometry BackdropClip(Size viewport, Rect card, double top, double cornerRadius, Point origin)
    {
        Vector offset = (Vector)origin;
        Point Project(double x, double y) => CoverFlow.ProjectPoint(_pose.Matrix.Transform(new Point3D(0.5 - x, 0.5 - y, -Thickness)), viewport) - offset;
        Point left = Project(0, top);
        Point right = Project(1, top);
        if (left.X >= right.X)
            return Geometry.Empty;

        double rx = cornerRadius / card.Width;
        double ry = cornerRadius / card.Height;
        const double tangent = 0.55228475;
        var clip = new StreamGeometry();
        using (StreamGeometryContext path = clip.Open())
        {
            path.BeginFigure(left, true, true);
            path.LineTo(right, true, false);
            path.LineTo(Project(1, 1 - ry), true, false);
            path.BezierTo(Project(1, 1 - ry * (1 - tangent)), Project(1 - rx * (1 - tangent), 1), Project(1 - rx, 1), true, false);
            path.LineTo(Project(rx, 1), true, false);
            path.BezierTo(Project(rx * (1 - tangent), 1), Project(0, 1 - ry * (1 - tangent)), Project(0, 1 - ry), true, false);
        }
        clip.Freeze();
        return clip;
    }

    private static double Interpolate(double from, double to, double progress) => from + (to - from) * progress;

    private static Material CreateSideMaterial()
    {
        var material = new DiffuseMaterial(new SolidColorBrush(Color.FromRgb(142, 142, 142)));
        material.Freeze();
        return material;
    }
}
