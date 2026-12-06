// 中核と単体プレビューが共有するデリゲートの型。設定の世代と拒否理由も境界で受け渡す。
global using PreviewDisplayFeature = System.Func<string, object?>;
global using PreviewDisplaySettingsRead = System.Func<(string Method, double Peak, bool ColorEnabled, long Generation)>;
global using PreviewDisplayToneWrite = System.Func<string, double, long, (bool Accepted, string Reason)>;
global using PreviewDisplaySettingsSubscribe = System.Func<System.Action, System.IDisposable>;
global using PreviewDisplayFactsRead = System.Func<object, (
    (nint Window, string Device, long Adapter, uint Source, uint Target, int Mode, int Advanced, uint Encoding, uint Depth,
        string Generation, string Reason) Display,
    (bool Supported, bool Active, bool Limited, bool HdrSupported, bool HdrEnabled, bool WideSupported, bool WideEnabled) Flags,
    (double? White, string WhiteReason, double? Min, double? Peak, double? Full, string Reason) Luminance,
    (System.Numerics.Vector2? Red, System.Numerics.Vector2? Green, System.Numerics.Vector2? Blue, System.Numerics.Vector2? White,
        string Reason) Chromaticity,
    (object Key, string Path, string Source, string Generation, System.Func<byte[]> Copy)? Profile,
    long Revision, System.Globalization.NumberFormatInfo NumberFormat, string Route)>;
global using PreviewDisplayStatusRead = System.Func<(bool CoreAvailable, bool ColorAvailable, string Behavior,
    string CoreReason, string ColorReason, bool? ControlsAvailable, string Owner, bool ImageFailure, bool ToneApplied,
    string ToneReason)>;
