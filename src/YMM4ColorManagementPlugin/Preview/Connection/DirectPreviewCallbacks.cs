global using DirectPreviewPrepare = System.Func<object, YukkuriMovieMaker.Player.Video.ITimelineSource,
    YukkuriMovieMaker.Commons.IGraphicsDevicesAndContext, (Vortice.Direct2D1.ID2D1Image? Output, System.Action<bool, bool>? Finish, bool CorrectStockSrgb)>;
global using DirectPreviewCallbacks = (System.Func<object, YukkuriMovieMaker.Player.Video.ITimelineSource,
    YukkuriMovieMaker.Commons.IGraphicsDevicesAndContext, (Vortice.Direct2D1.ID2D1Image? Output, System.Action<bool, bool>? Finish, bool CorrectStockSrgb)> Prepare,
    System.Action<object> RestoreClosing, System.Action<Vortice.Direct2D1.ID2D1DeviceContext6, Vortice.Direct2D1.ID2D1Bitmap1,
    Vortice.Direct2D1.ID2D1Image, System.Numerics.Vector2, Vortice.Direct2D1.InterpolationMode> DrawShadow,
    System.Func<(bool CoreAvailable, bool ColorAvailable, string Behavior, string CoreReason, string ColorReason,
        bool? ControlsAvailable, string Owner, bool ImageFailure, bool ToneApplied, string ToneReason)> ReadStatus,
    System.Func<System.Threading.Tasks.Task> Close);
