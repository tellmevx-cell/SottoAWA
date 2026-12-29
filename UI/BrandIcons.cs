using AwAUI.Svg;

namespace SottoAwA.UI;

/// <summary>
/// Cached static SVG documents for brand mark and UI glyphs not present in AwAUI.Icons.Lucide.
/// </summary>
public static class BrandIcons
{
    public static readonly SvgDocument SottoMark = SvgDocument.Parse(
        """<svg viewBox="0 0 24 24" width="20" height="20" fill="none"><path d="M12 2.5C6.75 2.5 2.5 6.3 2.5 11C2.5 13.45 3.65 15.65 5.5 17.2L4.2 21.3L8.7 19.3C9.75 19.6 10.85 19.75 12 19.75C17.25 19.75 21.5 15.95 21.5 11.25C21.5 6.55 17.25 2.5 12 2.5Z" fill="#2F7FE8"/><path d="M14.7 8.4C14.3 7.65 13.4 7.2 12.1 7.2C10.55 7.2 9.5 7.95 9.5 9.05C9.5 10.1 10.35 10.65 11.95 10.95L12.75 11.1C13.75 11.3 14.2 11.65 14.2 12.25C14.2 13 13.45 13.5 12.2 13.5C11.05 13.5 10.25 13.05 9.85 12.3L8.55 13.1C9.15 14.2 10.45 14.85 12.2 14.85C14.3 14.85 15.75 13.8 15.75 12.15C15.75 10.85 14.85 10.1 13.15 9.75L12.35 9.6C11.4 9.4 11.05 9.1 11.05 8.65C11.05 8.15 11.55 7.8 12.25 7.8C12.95 7.8 13.45 8.1 13.75 8.65L14.7 8.4Z" fill="#F7FAFF"/></svg>""");

    public static readonly SvgDocument CropSnip = SvgDocument.Parse(
        """<svg viewBox="0 0 24 24" width="16" height="16" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M6 2v14a2 2 0 0 0 2 2h14"/><path d="M18 22V8a2 2 0 0 0-2-2H2"/></svg>""");

    public static readonly SvgDocument SwapArrows = SvgDocument.Parse(
        """<svg viewBox="0 0 24 24" width="14" height="14" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M7 16 3 12l4-4"/><path d="M3 12h18"/><path d="M17 8l4 4-4 4"/></svg>""");

    public static readonly SvgDocument CompareSplit = SvgDocument.Parse(
        """<svg viewBox="0 0 24 24" width="15" height="15" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><rect x="3" y="4" width="18" height="16" rx="2"/><path d="M12 4v16"/></svg>""");

    public static readonly SvgDocument ScanText = SvgDocument.Parse(
        """<svg viewBox="0 0 24 24" width="15" height="15" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M3 7V5a2 2 0 0 1 2-2h2"/><path d="M17 3h2a2 2 0 0 1 2 2v2"/><path d="M21 17v2a2 2 0 0 1-2 2h-2"/><path d="M7 21H5a2 2 0 0 1-2-2v-2"/><path d="M7 8h8"/><path d="M7 12h10"/><path d="M7 16h6"/></svg>""");
}
