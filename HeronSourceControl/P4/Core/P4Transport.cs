namespace HeronSourceControl.Perforce;

public sealed record P4SyncEstimate(int Files, long Bytes, IReadOnlyDictionary<string, long> FileSizes);

/// <summary>
/// The target workspace and working directory for a P4 call. A null <see cref="Client"/> leaves client selection
/// to environment resolution (P4PORT, P4USER, and P4CLIENT). Calls with the same explicit connection identity
/// can share a connection; each call still supplies its working directory.
/// </summary>
public sealed record P4CallContext(string? Client, string WorkingDirectory)
{
    /// <summary>The login identity for the workspace connection; null inherits the environment.</summary>
    public string? User { get; init; }
    /// <summary>The target server address, specified together with <see cref="User"/>.</summary>
    public string? Port { get; init; }
    /// <summary>Use the default environment without an explicit client and use the current directory.</summary>
    public static P4CallContext ForEnvironment() => new(null, Environment.CurrentDirectory);

    public static P4CallContext ForClient(string? client, string workingDirectory) => new(client, workingDirectory);

    public static P4CallContext ForConnection(string? client, string workingDirectory, string user, string port) =>
        string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(port)
            ? new(client, workingDirectory)
            : new(client, workingDirectory) { User = user, Port = port };
}

/// <summary>The result of one P4 operation, including its success flag, failure category, user-facing detail, and informational output.</summary>
public sealed record P4Outcome(bool Success, P4FailureKind Kind, string Detail, IReadOnlyList<string> InfoLines)
{
    public static P4Outcome Ok { get; } = new(true, P4FailureKind.None, "", []);

    public static P4Outcome Fail(P4FailureKind kind, string detail, IReadOnlyList<string>? infoLines = null) =>
        new(false, kind, detail, infoLines ?? []);
}

/// <summary>
/// Command-level query failures are returned rather than thrown. The transport supplies a structured failure
/// category and detail so the caller can decide whether to fall back or report an error.
/// </summary>
public sealed record P4Query<T>(bool Success, P4FailureKind Kind, string Detail, T Value)
{
    public static P4Query<T> Ok(T value) => new(true, P4FailureKind.None, "", value);
    public static P4Query<T> Fail(P4FailureKind kind, string detail) => new(false, kind, detail, default!);
}

/// <summary>A mapping from <c>where</c>; <see cref="Unmapped"/> marks an excluded or unmapped path.</summary>
public sealed record P4Mapping(string DepotFile, string ClientFile, string LocalPath, bool Unmapped);

/// <summary>A complete tagged <c>opened</c> entry for the current workspace, used by the pending list.</summary>
public sealed record P4OpenedEntry(
    string DepotFile,
    string ClientFile,
    string Change,
    string Action,
    int HaveRevision,
    string FileType,
    string User);

/// <summary>Revision information from <c>fstat -Ro</c> for read-only conflict checks before syncing.</summary>
public sealed record P4OpenedRevision(string DepotFile, int? HaveRevision, int? HeadRevision, string HeadType, string Action)
{
    public string HeadAction { get; init; } = "";
}

internal static class P4OpenedRevisionRecords
{
    public static P4Query<IReadOnlyList<P4OpenedRevision>> Parse(
        IEnumerable<IReadOnlyDictionary<string, string>> records)
    {
        var revisions = new List<P4OpenedRevision>();
        foreach (var record in records)
        {
            var parsed = ParseRecord(record);
            if (!parsed.Success) return P4Query<IReadOnlyList<P4OpenedRevision>>.Fail(parsed.Kind, parsed.Detail);
            revisions.Add(parsed.Value);
        }
        return P4Query<IReadOnlyList<P4OpenedRevision>>.Ok(revisions);
    }

    internal static P4Query<P4OpenedRevision> ParseRecord(IReadOnlyDictionary<string, string> record)
    {
        var depotFile = Value(record, "depotFile");
        if (!depotFile.StartsWith("//", StringComparison.Ordinal)
            || !TryRevision(Value(record, "haveRev"), out var haveRev)
            || !TryRevision(Value(record, "headRev"), out var headRev))
            return P4Query<P4OpenedRevision>.Fail(P4FailureKind.Unknown, P4Text.Tr("transport.fstat.badRevision", "fstat 返回无法识别的版本信息：{0}", depotFile));
        return P4Query<P4OpenedRevision>.Ok(new(depotFile, haveRev, headRev, Value(record, "headType"), Value(record, "action"))
        {
            HeadAction = Value(record, "headAction")
        });
    }

    private static string Value(IReadOnlyDictionary<string, string> record, string key) =>
        record.TryGetValue(key, out var value) ? value : "";

    private static bool TryRevision(string text, out int? revision)
    {
        revision = null;
        if (text.Length == 0) return true;
        if (!int.TryParse(text, out var number) || number < 0) return false;
        revision = number;
        return true;
    }
}

/// <summary>Structured <c>p4 info</c> data, including the user, default client, host, and server and proxy addresses.</summary>
public sealed record P4ServerFacts(
    string UserName, string ClientName, string ClientHost, string ServerAddress, string ProxyAddress,
    string ClientRoot = "", string ClientStream = "");

/// <summary>A changelist summary from <c>changes</c>.</summary>
public sealed record P4ChangeSummary(long Change, DateTimeOffset SubmittedAt, string User, string Description);

/// <summary>A file entry from <c>describe</c>.</summary>
public sealed record P4DescribeFile(string DepotFile, int Revision, string Action);

/// <summary>The structured result of <c>describe</c>.</summary>
public sealed record P4DescribeSummary(long Change, IReadOnlyList<P4DescribeFile> Files);

/// <summary>A client summary from <c>clients</c>.</summary>
public sealed record P4ClientRecord(string Name, string Host, string Owner, string Root, string Stream);

/// <summary>A client spec from <c>client -o</c>; <see cref="Fields"/> retains the raw tagged fields, including numbered view entries.</summary>
public sealed record P4ClientSpecRecord(string Client, IReadOnlyDictionary<string, string> Fields)
{
    public string Root => Field("Root");
    public string Stream => Field("Stream");
    public string Owner => Field("Owner");
    public string Host => Field("Host");

    private string Field(string key) => Fields.TryGetValue(key, out var value) ? value : "";
}

/// <summary>Sync modes for the default command and the <c>-s</c>, <c>-f</c>, and <c>-q</c> options.</summary>
public enum P4SyncMode
{
    Normal,
    Safe,
    Force,
    Quiet
}

/// <summary>Diff modes for edited files (<c>-se</c>) and missing files (<c>-sd</c>).</summary>
public enum P4DiffMode
{
    Edited,
    Missing
}

/// <summary>
/// A sync request with mode and parallel-transfer options. <see cref="OnInfoLine"/> streams each user-visible
/// output line, including file completion lines, to the caller for progress reporting and logging.
/// </summary>
public sealed record P4SyncRequest(P4CallContext Context, IReadOnlyList<string> FileSpecs, P4SyncMode Mode = P4SyncMode.Normal)
{
    /// <summary>Do not report the batch as synced if any explicitly listed file does not exist.</summary>
    public bool RequireExistingFiles { get; init; }
    /// <summary>Null inherits server defaults; 1 (or 0) disables parallel transfer; values above 1 select the thread count.</summary>
    public int? ParallelThreads { get; init; }
    public Action<string>? OnInfoLine { get; init; }
    public Action<string>? OnFileCompleted { get; init; }
}

/// <summary>
/// The noninteractive P4 operations required by callers. Implementations own the transport (process or native
/// connection) and return structured results, so callers neither build command lines nor parse their output.
/// Command failures are returned through <see cref="P4Outcome.Fail"/> or <see cref="P4Query{T}.Fail"/>.
/// Cancellation and implementation failures, such as inability to establish the transport, may throw.
/// </summary>
public interface IP4Transport : IDisposable
{
    /// <summary>Verify the account's existing ticket before repairing the local environment. Sync preflight leaves the default workspace unchanged.</summary>
    Task<string> RepairEnvironment(string user, string port, string client, string root,
        IReadOnlyList<string> directories, CancellationToken token, bool setDefault = true) =>
        throw new NotSupportedException(P4Text.Tr("transport.unsupported.repairEnvironment", "当前 P4 传输不支持环境修正。"));
    Task<P4Query<string>> ReadSetting(string name, CancellationToken token);
    Task<P4Outcome> SetDefaultClient(string client, CancellationToken token);
    // ---- Session and identity ----

    /// <summary>Check the ticket without prompting or changing the ticket file, as with <c>login -s</c>.</summary>
    Task<P4TicketStatus> InspectTicket(P4CallContext context, CancellationToken token);

    /// <summary>Check trust as with <c>trust -n</c>, declining prompts and leaving the trust file unchanged.</summary>
    Task<P4TrustStatus> InspectTrust(P4CallContext context, CancellationToken token);

    /// <summary>Read server information equivalent to tagged <c>p4 info</c> output.</summary>
    Task<P4Query<P4ServerFacts>> GetServerFacts(P4CallContext context, CancellationToken token);

    // ---- Queries ----

    /// <summary>Resolve mappings as with tagged <c>where</c>. Unmapped paths produce a record marked <see cref="P4Mapping.Unmapped"/> or a failure.</summary>
    Task<P4Query<IReadOnlyList<P4Mapping>>> Where(P4CallContext context, IReadOnlyList<string> fileSpecs, CancellationToken token);

    /// <summary>Check file existence as with tagged <c>files -e -m N</c>.</summary>
    Task<P4Query<IReadOnlyList<string>>> Files(P4CallContext context, string fileSpec, int maxResults, CancellationToken token);

    /// <summary>Return client paths for mapped files with a live head revision (fstat -Op).</summary>
    Task<P4Query<IReadOnlyList<string>>> LiveClientFiles(P4CallContext context, IReadOnlyList<string> fileSpecs, CancellationToken token) =>
        Task.FromResult(P4Query<IReadOnlyList<string>>.Fail(P4FailureKind.Unknown, P4Text.Tr("transport.unsupported.liveClientFiles", "当前传输不支持批量查询已映射文件。")));

    /// <summary>List subdirectories as with tagged <c>dirs [-C] dirSpec</c>. Treat "no such file(s)" as an empty result.</summary>
    Task<P4Query<IReadOnlyList<string>>> Dirs(P4CallContext context, string dirSpec, CancellationToken token, bool clientMappedOnly = true) =>
        Task.FromResult(P4Query<IReadOnlyList<string>>.Fail(P4FailureKind.Unknown, P4Text.Tr("transport.unsupported.dirs", "当前传输不支持目录浏览。")));

    /// <summary>Estimate a sync as with tagged <c>sync -n</c>, returning file count, total bytes, and per-file sizes.</summary>
    Task<P4Query<P4SyncEstimate>> PreviewSync(P4CallContext context, string fileSpec, CancellationToken token);

    /// <summary>Preview explicit files in one <c>sync -n</c> call. Missing files are errors; an empty list must not select the entire workspace.</summary>
    Task<P4Query<P4SyncEstimate>> PreviewSyncBatch(P4CallContext context, IReadOnlyList<string> fileSpecs, CancellationToken token) =>
        Task.FromResult(P4Query<P4SyncEstimate>.Fail(P4FailureKind.Unknown, P4Text.Tr("transport.unsupported.previewSyncBatch", "当前传输不支持批量同步预估。")));

    /// <summary>Return user-visible update lines from <c>sync -n</c>. Treat "file(s) up-to-date" as an empty result.</summary>
    Task<P4Query<IReadOnlyList<string>>> SyncPreview(P4CallContext context, string fileSpec, CancellationToken token);

    /// <summary>Return depot paths from tagged <c>opened</c>. An empty result is not a failure.</summary>
    Task<P4Query<IReadOnlyList<string>>> OpenedFiles(P4CallContext context, string? fileSpec, CancellationToken token);

    /// <summary>Return complete tagged <c>opened</c> entries, including depot path, changelist, action, revision, and type.</summary>
    Task<P4Query<IReadOnlyList<P4OpenedEntry>>> OpenedEntries(P4CallContext context, string? fileSpec, CancellationToken token) =>
        Task.FromResult(P4Query<IReadOnlyList<P4OpenedEntry>>.Fail(P4FailureKind.Unknown, P4Text.Tr("transport.unsupported.openedEntries", "当前传输不支持查询 opened 详情。")));

    /// <summary>Read have and head revisions and file types only for files opened in the current workspace, as with <c>fstat -Ro</c>.</summary>
    Task<P4Query<IReadOnlyList<P4OpenedRevision>>> OpenedRevisions(P4CallContext context, string fileSpec, CancellationToken token);

    /// <summary>Return user-visible lines for files affected by <c>diff -se</c> or <c>diff -sd</c>.</summary>
    Task<P4Query<IReadOnlyList<string>>> Diff(P4CallContext context, string fileSpec, P4DiffMode mode, CancellationToken token);

    /// <summary>Preview <c>reconcile -n -a</c>. Treat "no file(s) to reconcile" as an empty result.</summary>
    Task<P4Query<IReadOnlyList<string>>> ReconcilePreview(P4CallContext context, string fileSpec, CancellationToken token);

    /// <summary>Return unresolved file identifiers from <c>resolve -n</c>. The transport parses CLI output or extracts tagged SDK fields.</summary>
    Task<P4Query<IReadOnlyList<string>>> ResolvePreview(P4CallContext context, IReadOnlyList<string> fileSpecs, CancellationToken token);

    /// <summary>Query streams and return raw tagged records, including Stream, Name, and Parent.</summary>
    Task<P4Query<IReadOnlyList<IReadOnlyDictionary<string, string>>>> Streams(P4CallContext context, string path, CancellationToken token);

    /// <summary>Read an existing stream spec as with <c>stream -o</c>, including Paths, Remapped, and Ignored.</summary>
    Task<P4Query<IReadOnlyDictionary<string, string>>> ReadStreamSpec(P4CallContext context, string stream, CancellationToken token) =>
        Task.FromResult(P4Query<IReadOnlyDictionary<string, string>>.Fail(P4FailureKind.Unknown, P4Text.Tr("transport.unsupported.readStreamSpec", "当前传输不支持读取 Stream 定义。")));

    // ---- changelist ----

    /// <summary>Query changelists as with tagged <c>changes [-l] -s status -m N specs</c>.</summary>
    Task<P4Query<IReadOnlyList<P4ChangeSummary>>> Changes(P4CallContext context, string status,
        IReadOnlyList<string> fileSpecs, int? maxResults, CancellationToken token, string? clientFilter = null,
        bool longDescription = false);

    /// <summary>Describe a changelist as with tagged <c>describe -s N</c>.</summary>
    Task<P4Query<P4DescribeSummary>> Describe(P4CallContext context, long change, CancellationToken token);

    /// <summary>Read the raw changelist form as with <c>change -o N</c> so callers can change only the fields they need.</summary>
    Task<P4Query<string>> ReadChangeSpec(P4CallContext context, long change, CancellationToken token) =>
        Task.FromResult(P4Query<string>.Fail(P4FailureKind.Unknown, P4Text.Tr("transport.unsupported.readChangeSpec", "当前 P4 传输不支持读取 CL 表单。")));

    /// <summary>
    /// Write a changelist form as with <c>change -i</c>, passing the form through the input channel rather than the command line.
    /// Use this to create a changelist or edit its description. Success includes the P4 output lines, including
    /// "Change N created." for a new changelist.
    /// </summary>
    Task<P4Outcome> WriteChangeSpec(P4CallContext context, string specForm, CancellationToken token) =>
        Task.FromResult(P4Outcome.Fail(P4FailureKind.Unknown, P4Text.Tr("transport.unsupported.writeChangeSpec", "当前 P4 传输不支持写入 CL 表单。")));

    /// <summary>
    /// Move opened files to a different changelist as with <c>reopen -c N specs</c>.
    /// A <paramref name="change"/> of 0 moves them to the default changelist. The files leave the original changelist.
    /// </summary>
    Task<P4Outcome> ReopenFiles(P4CallContext context, long change, IReadOnlyList<string> fileSpecs, CancellationToken token) =>
        Task.FromResult(P4Outcome.Fail(P4FailureKind.Unknown, P4Text.Tr("transport.unsupported.reopenFiles", "当前 P4 传输不支持挪动 CL 文件。")));

    /// <summary>
    /// Submit a changelist as with <c>submit -c N</c>. Server-side triggers apply as for any normal submit.
    /// </summary>
    Task<P4Outcome> SubmitChange(P4CallContext context, long change, CancellationToken token) =>
        Task.FromResult(P4Outcome.Fail(P4FailureKind.Unknown, P4Text.Tr("transport.unsupported.submitChange", "当前 P4 传输不支持提交 CL。")));

    // ---- Change operations ----

    /// <summary>Sync as with <c>sync [-s|-f|-q] [--parallel=threads=N] specs</c>, streaming progress through <see cref="P4SyncRequest.OnInfoLine"/>.</summary>
    Task<P4Outcome> Sync(P4SyncRequest request, CancellationToken token);

    /// <summary>Clean build files with <c>revert -w -c default</c>, discarding default changes and deleting files open for add. Treat "file(s) not opened" as success.</summary>
    Task<P4Outcome> RevertBuildCleanup(P4CallContext context, string fileSpec, CancellationToken token);

    /// <summary>Revert only metadata with <c>revert -k</c> and an optional changelist, leaving local files intact. Treat "file(s) not opened" as success.</summary>
    Task<P4Outcome> RevertMetadataOnly(P4CallContext context, string? changeList, string fileSpec, CancellationToken token);

    /// <summary>Auto-merge with <c>resolve -am</c>. Treat "no file(s) to resolve" as success.</summary>
    Task<P4Outcome> ResolveAuto(P4CallContext context, IReadOnlyList<string> fileSpecs, CancellationToken token);

    // ---- Workspace ----

    /// <summary>Query clients as with tagged <c>clients [-e name] [-m N]</c>.</summary>
    Task<P4Query<IReadOnlyList<P4ClientRecord>>> Clients(P4CallContext context, string? exactName, int? maxResults, CancellationToken token);

    /// <summary>Query workspaces for an owner as with <c>clients -u</c>, without changing the connection identity.</summary>
    async Task<P4Query<IReadOnlyList<P4ClientRecord>>> ClientsOwnedBy(P4CallContext context, string owner, string? nameFilter, CancellationToken token)
    {
        var result = await Clients(context, nameFilter, null, token).ConfigureAwait(false);
        return result.Success
            ? P4Query<IReadOnlyList<P4ClientRecord>>.Ok(result.Value.Where(client => client.Owner == owner).ToArray())
            : result;
    }

    /// <summary>Read a client spec as with tagged <c>client -o</c>.</summary>
    Task<P4Query<P4ClientSpecRecord>> ReadClientSpec(P4CallContext context, string client, CancellationToken token);

    /// <summary>Create a client as with <c>client -i</c>, passing the spec through the input channel rather than the command line.</summary>
    Task<P4Outcome> CreateClient(P4CallContext context, string specForm, CancellationToken token);

    /// <summary>Read the current user's highest protection level as with <c>protects -m</c>. Do not issue administrative deletes if this cannot be confirmed.</summary>
    Task<P4Query<string>> GetMaxProtection(P4CallContext context, CancellationToken token) =>
        Task.FromResult(P4Query<string>.Fail(P4FailureKind.PermissionDenied, P4Text.Tr("transport.unsupported.maxProtection", "当前 P4 传输无法确认管理员权限。")));

    /// <summary>Delete a client as with <c>client -d</c>. Use <paramref name="force"/> to delete another user's workspace.
    /// <paramref name="dropShelves"/> requires force and also removes shelved contents with <c>-Fd</c>.</summary>
    Task<P4Outcome> DeleteClient(P4CallContext context, string client, CancellationToken token, bool force = false,
        bool dropShelves = false);

    /// <summary>Delete a shelf as with <c>shelve -d -c N</c>. <paramref name="force"/> deletes another owner's shelf and requires admin rights.</summary>
    Task<P4Outcome> DeleteShelves(P4CallContext context, long change, CancellationToken token, bool force = false);

    /// <summary>Delete a pending changelist as with <c>change -d N</c>. <paramref name="force"/> deletes another owner's changelist and requires admin rights.</summary>
    Task<P4Outcome> DeleteChange(P4CallContext context, long change, CancellationToken token, bool force = false);
}

/// <summary>
/// The process-wide transport defaults to P4.NET and connects on the first command. The host can call
/// <see cref="Use"/> early in startup to supply another transport; the CLI transport is opt-in.
/// </summary>
public static class P4TransportEnvironment
{
    private static IP4Transport? _current;
    private static readonly object Gate = new();

    public static IP4Transport Default { get { lock (Gate) return _current ??= new Net.P4NetTransport(); } }

    public static void Use(IP4Transport transport)
    {
        ArgumentNullException.ThrowIfNull(transport);
        lock (Gate) _current = transport;
    }

    /// <summary>Dispose the current default transport. Hosts using the process-wide transport should call this on shutdown.</summary>
    public static void DisposeDefault()
    {
        IP4Transport? current;
        lock (Gate) { current = _current; _current = null; }
        try { current?.Dispose(); }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { }
    }
}
