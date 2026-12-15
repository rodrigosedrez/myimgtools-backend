namespace Domain.Enums;

public enum UserPlanTier
{
    Free = 0,
    Paid = 1
}

public static class UserPlanTierExtensions
{
    public static byte ToRabbitMqPriority(this UserPlanTier plan) => plan switch
    {
        UserPlanTier.Paid => 9,
        _ => 1
    };

    public static int DefaultInitialCredits(this UserPlanTier plan) => plan switch
    {
        UserPlanTier.Paid => 500,
        _ => 10
    };
}
