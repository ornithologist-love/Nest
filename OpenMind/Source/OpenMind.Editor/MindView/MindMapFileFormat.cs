namespace OpenMind.MindView;

/// <summary>
/// OpenMind支持的文档格式。
/// </summary>
public enum MindMapFileFormat
{
    /// <summary>
    /// 可读、可直接提交版本库的 Markdown 标题层级。
    /// </summary>
    Markdown,

    /// <summary>
    /// 便于和大纲类工具交换的 OPML。
    /// </summary>
    Opml,

    /// <summary>
    /// 常见脑图工具使用的 XMind 文件包。
    /// </summary>
    XMind,

    Xml,

    FreeMind,

    MindManager,

    MindNode,

    MindMaster,

    BaiduMindMap,

    MindNow,

    Image,

    Svg,

    WebP,

    Pdf,

    Word,

    Excel,

    PowerPoint,

    PlainText,

    TextBundle,

    Html,

    Json,

    Yaml,

    Csv,

    DrawIo,

    Visio,

    Gliffy,

    Lucid,

    /// <summary>OpenMind单文件，ZIP 内含节点树和图片。</summary>
    OpenMind
}
