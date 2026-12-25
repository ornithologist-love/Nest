# XmindParser

`../../Formats/XMind` reads the first sheet of an XMind archive. It prefers `content.json` when present and otherwise reads `content.xml` and legacy `styles.xml`. Metadata supplies the format version.

## Read a document

```csharp
using OpenMind.Formats.XMind;

var document = await XmindDocumentParser.ParseFileAsync(path);
var root = document.RootTopic;
Console.WriteLine($"{root.Title} {root.Structure} {root.Visual?.Fill}");
```

Use `XmindDocumentParser.Parse(stream)` with a seekable archive stream. The caller owns the stream. The topic tree includes notes, folded branches, positions, marker identifiers, boundary ranges, structure identifiers and visual properties resolved from the sheet theme and local styles. Embedded images are available as `Image` bytes alongside the original `ImageSource`. The parser reads resources from the archive only.

[OpenMind](../../README.md) maps these topics into its editable tree and stores the same visual properties in native documents.

## CLI

From this directory with the .NET 8 SDK or later, run

```powershell
dotnet run --project Source/XmindParser.Cli -- ./example.xmind -o ./output
```

The CLI prints and writes the first sheet to `output/example.json`. Without `-o` it writes to the current directory. The JSON keeps the sheet theme, topic styles and archive resource references. Keep the XMind archive for the image bytes. The Markdown outline contains titles only.
