namespace HeronSourceControl.Perforce;

public static class P4Results
{
    public static T Require<T>(this P4Query<T> query, string operation)
    {
        if (!query.Success) throw new P4Exception(P4Text.Tr("transport.require.failed", "{0}失败：{1}\n{2}", operation, query.Detail, P4Failure.Advice(query.Kind)));
        return query.Value;
    }

    public static void Require(this P4Outcome outcome, string operation)
    {
        if (!outcome.Success) throw new P4Exception(P4Text.Tr("transport.require.failed", "{0}失败：{1}\n{2}", operation, outcome.Detail, P4Failure.Advice(outcome.Kind)));
    }
}
