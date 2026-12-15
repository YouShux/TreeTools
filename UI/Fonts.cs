using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using Dalamud;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.GameFonts;
using Dalamud.Interface.ManagedFontAtlas;
using OmenTools.OmenService;
using TreeTools.Lifecycle;

namespace TreeTools.UI;

public static class Fonts
{
    public static IReadOnlyList<KeyValuePair<string, string>> GameFonts { get; } =
    [
        new("game:Axis", "Axis"),
        new("game:MiedingerMid", "Miedinger Medium"),
        new("game:Meidinger", "Miedinger"),
        new("game:TrumpGothic", "Trump Gothic")
    ];

    private static readonly ushort[] StandardGlyphRanges =
    [
        0x0020, 0x024F,
        0x2000, 0x27BF,
        0x3000, 0x312F,
        0x31F0, 0x33FF,
        0x4E00, 0x9FFF,
        0xFF00, 0xFFEF,
        0xFFFD, 0xFFFD,
        0
    ];

    private static readonly ushort[] KoreanGlyphRanges =
    [
        0x1100, 0x11FF,
        0x3130, 0x318F,
        0xA960, 0xA97F,
        0xAC00, 0xD7AF,
        0
    ];

    private static readonly ushort[] AsciiGlyphRanges = [0x0020, 0x007E, 0];

    private static readonly Dictionary<float, IFontHandle>            UIHandles            = [];
    private static readonly Dictionary<float, IFontHandle>            AsciiHandles         = [];
    private static readonly ConditionalWeakTable<IFontHandle, object> ObservedFonts        = new();
    private static readonly object                                    ObservedFontsLock    = new();
    private static IReadOnlyList<KeyValuePair<string, string>>        InstalledFonts       = [];
    private static object?                                            InstalledFontsSource;
    private static string                                             CurrentPath          = string.Empty;
    private static float                                              CurrentSize;
    private static int                                                CurrentFaceIndex;
    private static bool                                               IncludeKoreanGlyphs;
    private static IFontHandle?                                       CachedDefaultFont;
    private static IFontAtlas?                                        UIAtlas;
    private static long                                               RevisionValue;

    public static long Revision => Interlocked.Read(ref RevisionValue);

    public static void SetIncludeKoreanGlyphs(bool include)
    {
        if (IncludeKoreanGlyphs == include)
            return;
        IncludeKoreanGlyphs = include;
        if (UIHandles.Count > 0)
            Dispose();
    }

    public static IFontHandle Observe(IFontHandle font)
    {
        if (ObservedFonts.TryGetValue(font, out _))
            return font;
        lock (ObservedFontsLock)
        {
            if (!ObservedFonts.TryGetValue(font, out _))
            {
                font.ImFontChanged += OnFontChanged;
                ObservedFonts.Add(font, new());
            }
        }
        return font;
    }

    private static void OnFontChanged(IFontHandle font, ILockedImFont lockedFont) =>
        Interlocked.Increment(ref RevisionValue);

    internal static IFontAtlas Initialize(IUiBuilder uiBuilder, FeatureLifetime lifetime)
    {
        ArgumentNullException.ThrowIfNull(uiBuilder);
        if (UIAtlas is not null)
            throw new InvalidOperationException("TreeTools 字体资源已由另一个运行实例持有。");
        var atlas = uiBuilder.CreateFontAtlas(FontAtlasAutoRebuildMode.Disable, debugName: "TreeTools");
        try
        {
            atlas.RebuildRecommend += Rebuild;
            lifetime.OnStopping(() => atlas.RebuildRecommend -= Rebuild);
            UIAtlas = atlas;
            return atlas;
        }
        catch
        {
            atlas.RebuildRecommend -= Rebuild;
            atlas.Dispose();
            throw;
        }

        void Rebuild()
        {
            if (lifetime.IsStopping)
                return;
            // BuildFontsAsync 会继承调用方调度器，必须由后台任务发起。
            lifetime.RunBackground(token => token.IsCancellationRequested ? Task.CompletedTask : atlas.BuildFontsAsync());
        }
    }

    internal static void Shutdown()
    {
        try
        {
            Dispose();
        }
        finally
        {
            lock (ObservedFontsLock)
            {
                foreach (var observed in ObservedFonts)
                    observed.Key.ImFontChanged -= OnFontChanged;
                ObservedFonts.Clear();
            }
            Interlocked.Increment(ref RevisionValue);
            UIAtlas              = null;
            InstalledFonts       = [];
            InstalledFontsSource = null;
            CurrentPath          = string.Empty;
            CurrentSize          = 0;
            CurrentFaceIndex     = 0;
            IncludeKoreanGlyphs  = false;
            CachedDefaultFont    = null;
        }
    }

    public static bool TryGetGameFamily
    (
        string             path,
        out GameFontFamily family
    )
    {
        family = path switch
        {
            "game:Axis" => GameFontFamily.Axis,
            "game:MiedingerMid" => GameFontFamily.MiedingerMid,
            "game:Meidinger" => GameFontFamily.Meidinger,
            "game:TrumpGothic" => GameFontFamily.TrumpGothic,
            _ => GameFontFamily.Undefined
        };
        return family != GameFontFamily.Undefined;
    }

    public static IReadOnlyList<KeyValuePair<string, string>> GetInstalledFonts()
    {
        var manager = FontManager.Instance();
        if (ReferenceEquals(InstalledFontsSource, manager.InstalledFontFamilies))
            return InstalledFonts;

        var result = new List<KeyValuePair<string, string>>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var family in manager.InstalledFontFamilies)
        {
            foreach (var face in family.Value)
            {
                if (string.IsNullOrWhiteSpace(face.FilePath) || !seenPaths.Add(face.FilePath))
                    continue;

                var familyName = string.IsNullOrWhiteSpace(face.FamilyName) ? family.Key : face.FamilyName;
                var label = string.IsNullOrWhiteSpace(face.SubfamilyName) ||
                            string.Equals(face.SubfamilyName, "Regular", StringComparison.OrdinalIgnoreCase)
                    ? familyName
                    : $"{familyName} {face.SubfamilyName}";
                result.Add(new(face.FilePath, label));
            }
        }

        InstalledFonts       = result;
        InstalledFontsSource = manager.InstalledFontFamilies;
        return InstalledFonts;
    }

    public static IFontHandle GetUIFont(float scale = 1f)
    {
        var manager = FontManager.Instance();
        var path = manager.Config.FontFileName;
        var baseSize = manager.GetActualFontSize(1f);
        var faceIndex = manager.Config.FontFaceIndex;
        if (CurrentPath != path || CurrentSize != baseSize || CurrentFaceIndex != faceIndex)
        {
            Dispose();
            CurrentPath      = path;
            CurrentSize      = baseSize;
            CurrentFaceIndex = faceIndex;
        }
        if (scale == 1f && CachedDefaultFont is { Available: true } cachedDefault)
            return cachedDefault;
        var size = scale == 1f ? baseSize : manager.GetActualFontSize(scale);
        if (!UIHandles.TryGetValue(size, out var font))
        {
            var isGameFont = TryGetGameFamily(path, out var family);
            font = isGameFont ? CreateGameFont(family, size) : CreateFileFont(path, faceIndex, size);
            UIHandles.Add(size, font);
        }
        if (font.Available)
        {
            var observed = Observe(font);
            if (scale == 1f)
                CachedDefaultFont = observed;
            return observed;
        }
        return Observe(manager.GetUIFont(scale));
    }

    public static IFontHandle GetUIAsciiFont(float scale = 1f)
    {
        var manager = FontManager.Instance();
        var path = manager.Config.FontFileName;
        var baseSize = manager.GetActualFontSize(1f);
        var faceIndex = manager.Config.FontFaceIndex;
        if (CurrentPath != path || CurrentSize != baseSize || CurrentFaceIndex != faceIndex)
        {
            Dispose();
            CurrentPath      = path;
            CurrentSize      = baseSize;
            CurrentFaceIndex = faceIndex;
        }
        var size = scale == 1f ? baseSize : manager.GetActualFontSize(scale);
        if (!AsciiHandles.TryGetValue(size, out var font))
        {
            var isGameFont = TryGetGameFamily(path, out var family);
            font = CreateFont(tk =>
            {
                tk.Font = isGameFont
                    ? tk.AddGameGlyphs(new GameFontStyle(family, size), null, default)
                    : File.Exists(path)
                        ? tk.AddFontFromFile(path, new()
                          {
                              SizePx = size, PixelSnapH = true, FontNo = faceIndex, GlyphRanges = AsciiGlyphRanges
                          })
                        : tk.AddDalamudDefaultFont(size, AsciiGlyphRanges);
            });
            AsciiHandles.Add(size, font);
        }
        return font.Available ? Observe(font) : GetUIFont(1f);
    }

    public static IFontHandle CreateGameFont
    (
        GameFontFamily family,
        float          size
    ) => CreateFont(size, tk => tk.AddGameGlyphs(new GameFontStyle(family, size), null, default),
        2, StandardGlyphRanges, IncludeKoreanGlyphs);

    /// <summary>在本库独立图集中创建字体，重建工作由运行作用域在后台持有。</summary>
    public static IFontHandle CreateFont(Action<IFontAtlasBuildToolkitPreBuild> build) =>
        (UIAtlas ?? throw new InvalidOperationException("TreeTools 运行上下文尚未初始化。"))
        .NewDelegateFontHandle(e => e.OnPreBuild(build));

    private static IFontHandle CreateFileFont
    (
        string path,
        int    faceIndex,
        float  size
    ) => CreateFont(size, tk => File.Exists(path)
        ? tk.AddFontFromFile(path, new()
          {
              SizePx = size, PixelSnapH = true, FontNo = faceIndex, GlyphRanges = StandardGlyphRanges
          })
        : tk.AddDalamudDefaultFont(size, StandardGlyphRanges),
        1, IncludeKoreanGlyphs ? KoreanGlyphRanges : null, false);

    private static IFontHandle CreateFont
    (
        float                                           size,
        Func<IFontAtlasBuildToolkitPreBuild, ImFontPtr> build,
        int                                             fallbackFaceIndex,
        ushort[]?                                       fallbackRanges,
        bool                                            appendKoreanFallback
    ) =>
        CreateFont(tk =>
        {
            var font = build(tk);
            tk.AddGameSymbol(new()
            {
                SizePx = size, MergeFont = font
            });
            tk.AddFontAwesomeIconFont(new()
            {
                SizePx = size, MergeFont = font
            });
            if (fallbackRanges is not null)
            {
                tk.AddDalamudAssetFont(DalamudAsset.NotoSansCjkRegular,
                    new()
                    {
                        SizePx = size, MergeFont = font, FontNo = fallbackFaceIndex, GlyphRanges = fallbackRanges
                    });
            }
            if (appendKoreanFallback)
            {
                tk.AddDalamudAssetFont(DalamudAsset.NotoSansCjkRegular,
                    new()
                    {
                        SizePx = size, MergeFont = font, FontNo = 1, GlyphRanges = KoreanGlyphRanges
                    });
            }
            tk.Font = font;
        });

    public static void Dispose()
    {
        Interlocked.Increment(ref RevisionValue);
        List<Exception>? errors = null;
        foreach (var font in UIHandles.Values)
        {
            try
            {
                font.Dispose();
            }
            catch (Exception exception)
            {
                (errors ??= []).Add(exception);
            }
        }
        UIHandles.Clear();
        foreach (var font in AsciiHandles.Values)
        {
            try
            {
                font.Dispose();
            }
            catch (Exception exception)
            {
                (errors ??= []).Add(exception);
            }
        }
        AsciiHandles.Clear();
        CachedDefaultFont = null;
        if (errors is not null)
            throw new AggregateException("TreeTools 字体资源释放失败。", errors);
    }
}
