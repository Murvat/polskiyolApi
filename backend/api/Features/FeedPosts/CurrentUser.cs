namespace PolskiYol.Features;

public sealed record CurrentUser(Guid UserId, UserRole Role);

public enum UserRole
{
    None,
    Teacher,
    Student,
    Admin
}
