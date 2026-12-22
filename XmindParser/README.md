# XmindParser

A C# CLI tool that parses XMind files and exports them to clean JSON format.

XMind files are essentially ZIP archives containing data in either XML (older format) or JSON (newer format). This tool automatically detects the format based on the `dataStructureVersion` in `metadata.json` and parses accordingly.

## Features

- Supports both XMind formats:
  - **Version 1**: Uses `content.xml` (older format)
  - **Version 2+**: Uses `content.json` (newer format)
- Automatic format detection via `metadata.json`
- Extracts only essential fields: `rootTopic`, `attached`, `title`, `children`
- Outputs human-readable JSON (non-ASCII characters preserved)
- Customizable output directory

## Requirements

- .NET 8.0 SDK or later

## Usage

### Command Syntax

```bash
XmindParser <input> [options]
```

**Arguments:**
- `<input>` - Path to the XMind file to parse

**Options:**
- `-o, --output <output>` - Output directory (default: current directory)

### Build and Run

```bash
# Build the project
dotnet build

# Run the parser (output to current directory)
dotnet run -- path/to/your_file.xmind

# Run with custom output directory
dotnet run -- path/to/your_file.xmind -o path/to/output_dir
```

### Publish as Executable

```bash
# Publish for Release
dotnet publish -c Release -o ./bin/publish

# Run the executable
./bin/publish/XmindParser.exe path/to/your_file.xmind
./bin/publish/XmindParser.exe path/to/your_file.xmind -o path/to/output_dir
```

### Output

The parsed JSON will be:
- Displayed in the console
- Saved to `<output_dir>/<input_filename>.json`

If no output directory is specified, the file is saved to the current directory.

## Examples

```bash
# Parse to current directory
dotnet run -- "Java编程思想.xmind"
# Output: ./Java编程思想.json

# Parse to custom directory
dotnet run -- "Java编程思想.xmind" -o ./output
# Output: ./output/Java编程思想.json

# Using published executable
./bin/publish/XmindParser.exe "RelocationCheckList.xmind" -o ./results
# Output: ./results/RelocationCheckList.json
```

## Format Detection

The tool checks `metadata.json` for `dataStructureVersion`:
- `>= 2`: Parses `content.json`
- `< 2` or missing: Parses `content.xml`