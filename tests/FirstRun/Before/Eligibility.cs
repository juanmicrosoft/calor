namespace Rewards;

public static class Eligibility
{
    public static bool Qualifies(int points)
    {
        return points >= 100;
    }
}
