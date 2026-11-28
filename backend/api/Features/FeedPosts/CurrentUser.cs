namespace PolskiYol.Features;

public sealed record CurrentUser(Guid Id, CurrentUserRole Role);

public enum CurrentUserRole
{
    None,
    Teacher,
    Student
}
