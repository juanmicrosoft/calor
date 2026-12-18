using System;
using Rewards;

IEligibility rule = new RewardsRule();
foreach (var (points, expected) in new[] { (int.MinValue, false), (99, false), (100, true), (int.MaxValue, true) })
{
    if (rule.Qualifies(points) != expected)
        throw new InvalidOperationException($"Expected Qualifies({points}) == {expected}");
}
Console.WriteLine("Eligibility: all four cases passed.");

interface IEligibility
{
    bool Qualifies(int points);
}

sealed class RewardsRule : IEligibility
{
    public bool Qualifies(int points) => Eligibility.Qualifies(points);
}
