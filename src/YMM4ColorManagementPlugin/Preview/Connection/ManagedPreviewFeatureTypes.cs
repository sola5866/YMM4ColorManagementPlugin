global using ManagedPreviewPlanner = System.Func<object,
    (string Profile, double White, double Peak, bool Working, bool MustNotReExpand, string Fingerprint,
        double ContentPeak, bool Appearance, bool Icc, bool Direct, int Width, int Height),
    ((long Host, long Root, long Source, int Domain, long Generation, long Sequence, long PositionTicks) Id,
     (string Encoding, string Primaries, string Transfer, string Matrix, string Range, string Alpha, string Format,
        double White, double Peak, double? Unit, string Reference, string Luminance, bool NeedsHlgOotf) WorkingColor,
     (float Left, float Top, float Right, float Bottom) DrawingBounds),
    (string Method, double Peak, long Generation),
    (bool Transport, bool Delivery, bool FormatKnown, string Generation, bool BaseApplies, bool DirectAvailable),
    System.Func<string, object?>>;

// これらのハンドルは待機中の描画資源を保持する。Draw ごとの借用と GPU の完了確認はホストが管理する。
global using ManagedPresentationCreate = System.Func<(System.Func<object, nint, int, int, long, System.IDisposable?> Take,
    System.Action<object, nint, int, int, long, System.IDisposable> Return, System.Action Release)>;

global using ManagedPresentationRefreshSelect = System.Func<
    (string Generation, string Target, string Profile, long Revision)?,
    (string Generation, string Target, string Profile, long Revision), string?>;

global using ManagedPresentationDecide = System.Func<bool, bool, bool, bool, bool, bool,
    (bool RestoreStock, bool Recreate, bool DrawNativeGraph)>;

global using ManagedPreviewFrameUpdate = (
    (long Host, long Root, long Source, int Domain, long Generation, long Sequence, long PositionTicks) Id,
    (string Encoding, string Primaries, string Transfer, string Matrix, string Range, string Alpha, string Format,
        double White, double Peak, double? Unit, string Reference, string Luminance, bool NeedsHlgOotf) WorkingColor,
    (float Left, float Top, float Right, float Bottom) DrawingBounds);
