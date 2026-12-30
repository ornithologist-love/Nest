using System.Globalization;

namespace HeronUAssetDiff;

// A request to open P4V never proves submission. Numbered changes have a
// server-side identity; default only has a workspace, a history baseline and paths.
internal sealed record P4SubmitCheck(P4WorkspaceRecord Workspace, PendingChangelistItem Requested, int? PreviousChange);

internal enum P4SubmitOutcome { Unconfirmed, Pending, PendingSaved, PendingBlocked, Related, Submitted, Renumbered }

internal sealed record P4SubmitStatus(P4SubmitOutcome Outcome, string Message, int? SubmittedNumber,
    int? PendingNumber, int SubmittedStillOpen, PendingFileItem[] OpenFiles);

internal sealed record P4SubmitHolder(string User, string Workspace, int FileCount);

public sealed partial class P4ChangelistSource
{
    static async Task<int[]> RecentSubmissionsAsync(P4WorkspaceRecord ws, int? after, CancellationToken token)
    {
        var user = string.IsNullOrWhiteSpace(ws.P4User) ? ws.Owner : ws.P4User;
        if (string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(ws.Name))
            throw new IOException(Tr("submit.accountUnknown"));
        string[] range = after == null ? [] : ["-e", checked(after.Value + 1).ToString(CultureInfo.InvariantCulture)];
        var result = await RunAsync(ws.Root, ["-ztag", "-Mj", "changes", "-s", "submitted", "-u", user,
            "-c", ws.Name, "-m", after == null ? "1" : "5", .. range], QueryTimeout, token, connection: ws.ToConnection())
            .ConfigureAwait(false);
        var rows = ReadTagged(result.Output);
        ThrowIfFailed(result, rows);
        return rows.Where(row => Value(row, "client") == ws.Name && Value(row, "user") == user)
            .Select(Submission).Select(s => s.Change).Where(n => n > (after ?? 0)).ToArray();
    }

    internal static async Task<P4SubmitCheck> BeginSubmitCheckAsync(P4WorkspaceRecord ws, PendingChangelistItem prepared,
        CancellationToken token)
    {
        int? before = null;
        if (prepared.IsDefault)
        {
            try { before = (await RecentSubmissionsAsync(ws, null, token).ConfigureAwait(false)).FirstOrDefault(); }
            catch (IOException) when (!token.IsCancellationRequested) { /* Can still report which files remain open. */ }
        }
        return new(ws, prepared, before);
    }

    internal static async Task<P4SubmitStatus> ReadSubmitStatusAsync(P4SubmitCheck check, PendingSnapshot current, CancellationToken token)
    {
        var (ws, requested, before) = check;
        if (ws != current.Workspace) throw new InvalidOperationException(Tr("submit.workspaceChanged"));
        var paths = requested.Files.Select(f => f.DepotPath).ToHashSet(StringComparer.Ordinal);
        var pending = FindSubmitPending(check, current, paths);
        P4SubmissionDetails? submitted = null;
        string? historyError = null;

        // A numbered pending CL is stronger evidence than default's history heuristic.
        // If the requested number is absent, describe can follow its old number.
        // For default, a history match is only a lead, not proof of which P4V action ran.
        try
        {
            int[] candidates = requested.IsDefault && before.HasValue && (pending == null || pending.IsDefault)
                ? await RecentSubmissionsAsync(ws, before, token).ConfigureAwait(false)
                : !requested.IsDefault && pending == null ? [requested.Number] : [];
            foreach (var number in candidates)
            {
                var candidate = await DescribeSubmissionAsync(ws, number, token).ConfigureAwait(false);
                if (!IsRelatedSubmission(ws, paths, candidate)) continue;
                submitted = candidate;
                break;
            }
        }
        catch (IOException error) when (!token.IsCancellationRequested)
        {
            historyError = error.Message;
        }

        string[] blockers = [];
        if (submitted == null && pending != null)
        {
            var selected = pending.Files.Where(f => paths.Contains(f.DepotPath)).ToArray();
            try
            {
                var live = await FileStatusAsync(ws, selected.Select(f => f.DepotPath).ToArray(), token).ConfigureAwait(false);
                blockers = live.Where(f => f.Open && f.Change == pending.Number).Select(f => f.SubmitIssue)
                    .Where(issue => issue.Length > 0).Distinct().ToArray();
            }
            catch (IOException) when (!token.IsCancellationRequested) { /* The pending list still shows what was saved. */ }
        }

        P4SubmitHolder[]? otherHolders = null;
        try
        {
            var rows = paths.Count == 0 ? [] : await WorkspaceCommandAsync(ws, ["opened", "-a"], paths.ToArray(), token,
                allowEmpty: true).ConfigureAwait(false);
            otherHolders = rows.Where(row => Value(row, "client") != ws.Name && paths.Contains(Value(row, "depotFile")))
                .GroupBy(row => (User: Value(row, "user"), Workspace: Value(row, "client")))
                .Select(g => new P4SubmitHolder(g.Key.User, g.Key.Workspace,
                    g.Select(row => Value(row, "depotFile")).Distinct(StringComparer.Ordinal).Count())).ToArray();
        }
        catch (IOException) when (!token.IsCancellationRequested) { /* A failed occupancy read does not invalidate submit history. */ }

        return EvaluateSubmitStatus(check, current, submitted, blockers, otherHolders, historyError);
    }

    static bool IsRelatedSubmission(P4WorkspaceRecord ws, HashSet<string> paths, P4SubmissionDetails submitted) =>
        submitted.Header.User == (string.IsNullOrWhiteSpace(ws.P4User) ? ws.Owner : ws.P4User) &&
        submitted.Header.Client == ws.Name && submitted.Files.Any(f => paths.Contains(f.Version.DepotPath));

    static PendingChangelistItem? FindSubmitPending(P4SubmitCheck check, PendingSnapshot current, HashSet<string> paths)
    {
        if (!check.Requested.IsDefault)
            return current.Changelists.FirstOrDefault(cl => cl.Number == check.Requested.Number);

        // A failed default submit or Save can move all or a subset of the reviewed files to a new CL.
        // Never associate an unrelated CL that merely overlaps, or guess among multiple numbered CLs.
        var numbered = current.Changelists.Where(cl => OwnsChange(check.Workspace, cl) && cl.Files.Count > 0 &&
            cl.Files.All(f => paths.Contains(f.DepotPath))).Take(2).ToArray();
        return numbered.Length == 1 ? numbered[0] :
            current.Changelists.FirstOrDefault(cl => cl.IsDefault && cl.Files.Any(f => paths.Contains(f.DepotPath)));
    }

    internal static P4SubmitStatus EvaluateSubmitStatus(P4SubmitCheck check, PendingSnapshot current,
        P4SubmissionDetails? submitted, IReadOnlyList<string> blockers, IReadOnlyList<P4SubmitHolder>? otherHolders,
        string? historyError = null)
    {
        var (ws, requested, _) = check;
        var paths = requested.Files.Select(f => f.DepotPath).ToHashSet(StringComparer.Ordinal);
        var open = current.Changelists.SelectMany(c => c.Files).Where(f => paths.Contains(f.DepotPath)).ToArray();
        var pending = FindSubmitPending(check, current, paths);
        var changes = open.Select(f => f.ChangeNumber).Distinct().Order().Select(n => n == 0 ? "default" : $"CL {n}").ToArray();
        var owners = open.Select(f => f.User).Where(u => !string.IsNullOrWhiteSpace(u)).Distinct().ToArray();
        var separator = Tr("common.listSeparator");
        var local = open.Length == 0 ? Tr("submit.noLocalCheckout") :
            Tr("submit.localStillOpen", open.Length,
                owners.Length == 0 ? "" : Tr("submit.ownersWrap", string.Join(separator, owners)),
                string.Join(separator, changes.Take(3)) + (changes.Length > 3 ? Tr("submit.moreChanges", changes.Length) : ""));
        var others = otherHolders switch
        {
            null => Tr("submit.otherCheckoutUnknown"),
            { Count: 0 } => Tr("submit.noOtherCheckout"),
            _ => Tr("submit.otherHolders", string.Join(separator, otherHolders.OrderBy(h => h.User, StringComparer.Ordinal)
                .ThenBy(h => h.Workspace, StringComparer.Ordinal).Select(h => Tr("submit.holderCount", h.User, h.Workspace, h.FileCount))))
        };
        var occupancy = Tr("submit.occupancy", local, others);

        if (submitted != null && (pending == null || pending.IsDefault && blockers.Count == 0) &&
            IsRelatedSubmission(ws, paths, submitted))
        {
            var id = submitted.Header.Change;
            var outcome = requested.IsDefault ? P4SubmitOutcome.Related :
                id == requested.Number ? P4SubmitOutcome.Submitted : P4SubmitOutcome.Renumbered;
            var title = outcome switch
            {
                P4SubmitOutcome.Related => Tr("submit.relatedSubmit", id),
                P4SubmitOutcome.Renumbered => Tr("submit.renumbered", requested.Number, id),
                _ => Tr("submit.submittedCl", id)
            };
            var included = submitted.Files.Select(f => f.Version.DepotPath).Where(paths.Contains).ToHashSet(StringComparer.Ordinal);
            var stillOpen = open.Count(f => included.Contains(f.DepotPath));
            var match = included.Count == paths.Count ? Tr("submit.includesAll", included.Count) :
                Tr("submit.includesSome", paths.Count, included.Count);
            if (stillOpen > 0) match += Tr("submit.stillOpenSuffix", stillOpen);
            return new(outcome, $"{title} · {match}{occupancy}", id, null, stillOpen, open);
        }

        if (pending != null)
        {
            var label = pending.IsDefault ? "default" : $"CL {pending.Number}";
            var saved = !pending.IsDefault && !string.IsNullOrWhiteSpace(pending.Description);
            var count = pending.Files.Count(f => paths.Contains(f.DepotPath));
            var kept = count == 0 ? Tr("submit.stillPendingGone", label) :
                Tr("submit.stillPendingCount", label, saved ? Tr("submit.keptDescription") : "", count);
            var outcome = blockers.Count > 0 ? P4SubmitOutcome.PendingBlocked :
                requested.IsDefault && saved ? P4SubmitOutcome.PendingSaved : P4SubmitOutcome.Pending;
            var title = outcome == P4SubmitOutcome.PendingBlocked ? Tr("submit.blockedTitle", string.Join(Tr("common.listSeparator"), blockers)) : Tr("submit.notSubmitted");
            // P4V does not report whether the user attempted submit or just saved/canceled.
            var retry = outcome == P4SubmitOutcome.PendingBlocked ? Tr("submit.retryAfterFix") :
                saved && count > 0 ? Tr("submit.continueIfFailed") : "";
            return new(outcome, $"{title} · {kept}{retry}{occupancy}", null, count == 0 ? null : pending.Number, 0, open);
        }

        var unknown = historyError ?? (open.Length == 0 ? Tr("submit.noSubmittedRecord") :
            Tr("submit.noSubmittedCheckPending"));
        return new(P4SubmitOutcome.Unconfirmed, Tr("submit.resultUnconfirmed", unknown, occupancy), null, null, 0, open);
    }
}
