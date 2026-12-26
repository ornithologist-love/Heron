namespace Heron.Perforce;

public static class P4Results
{
    public static T Require<T>(this P4Query<T> query, string operation)
    {
        if (!query.Success) throw new P4Exception($"{operation}失败：{query.Detail}\n{P4Failure.Advice(query.Kind)}");
        return query.Value;
    }

    public static void Require(this P4Outcome outcome, string operation)
    {
        if (!outcome.Success) throw new P4Exception($"{operation}失败：{outcome.Detail}\n{P4Failure.Advice(outcome.Kind)}");
    }
}
