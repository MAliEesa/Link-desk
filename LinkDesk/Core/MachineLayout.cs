namespace LinkDesk
{
    /// <summary>
    /// Relative placement of the remote machine with respect to the local machine.
    /// </summary>
    public enum RelativePosition
    {
        Left = 0,
        Right = 1,
        Top = 2,
        Bottom = 3
    }
}

namespace LinkDesk.Core
{
    /// <summary>
    /// Stores the spatial relationship between the local PC and the remote PC,
    /// plus virtual desktop bounds for coordinate normalization and edge hand-off.
    /// Uses IScreenMetrics so it works identically on Windows and Linux (X11/Wayland).
    /// </summary>
    public sealed class MachineLayout
    {
        private readonly IScreenMetrics _screenMetrics;

        public string LocalMachineName { get; set; } = "This PC";
        public string RemoteMachineName { get; set; } = "Remote PC";

        /// <summary>
        /// Where the remote machine sits relative to this machine.
        /// For example, Right means moving off the right edge enters the remote machine's left edge.
        /// </summary>
        public RelativePosition RemotePosition { get; set; } = RelativePosition.Right;

        public ScreenRect LocalVirtualBounds { get; private set; }
        public (int Width, int Height) RemoteScreenSize { get; private set; } = (1920, 1080);

        public MachineLayout(IScreenMetrics screenMetrics)
        {
            _screenMetrics = screenMetrics;
            RefreshLocalBounds();
        }

        public void RefreshLocalBounds()
        {
            ScreenRect bounds = _screenMetrics.GetVirtualScreenBounds();
            LocalVirtualBounds = bounds.Width > 0 && bounds.Height > 0
                ? bounds
                : new ScreenRect(0, 0, 1920, 1080);
        }

        public void UpdateRemoteScreenSize(int width, int height)
        {
            if (width > 0 && height > 0)
            {
                RemoteScreenSize = (width, height);
            }
        }

        /// <summary>
        /// Returns the opposite relative position (e.g., if A sees B on Right, B sees A on Left).
        /// </summary>
        public static RelativePosition Opposite(RelativePosition pos) => pos switch
        {
            RelativePosition.Left => RelativePosition.Right,
            RelativePosition.Right => RelativePosition.Left,
            RelativePosition.Top => RelativePosition.Bottom,
            RelativePosition.Bottom => RelativePosition.Top,
            _ => RelativePosition.Left
        };

        /// <summary>
        /// Normalizes a local screen point (x, y) into [0..1] coordinates across LocalVirtualBounds.
        /// </summary>
        public (double Nx, double Ny) NormalizeLocalPoint(int x, int y)
        {
            ScreenRect b = LocalVirtualBounds;
            double nx = Math.Clamp((double)(x - b.Left) / Math.Max(1, b.Width - 1), 0.0, 1.0);
            double ny = Math.Clamp((double)(y - b.Top) / Math.Max(1, b.Height - 1), 0.0, 1.0);
            return (nx, ny);
        }

        /// <summary>
        /// Converts normalized [0..1] coordinates into local virtual screen pixel coordinates.
        /// </summary>
        public (int X, int Y) DenormalizeToLocalPoint(double nx, double ny)
        {
            ScreenRect b = LocalVirtualBounds;
            int x = b.Left + (int)Math.Round(Math.Clamp(nx, 0.0, 1.0) * Math.Max(1, b.Width - 1));
            int y = b.Top + (int)Math.Round(Math.Clamp(ny, 0.0, 1.0) * Math.Max(1, b.Height - 1));
            return (x, y);
        }
    }
}
