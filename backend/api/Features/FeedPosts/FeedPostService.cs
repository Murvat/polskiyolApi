namespace PolskiYol.Features;

public static class FeedPostService
{
    public static IQueryable<FeedPost> GetAccessiblePosts(
        CurrentUser currentUser, IQueryable<FeedPost> source) =>
        currentUser.Role switch
        {
            UserRole.Admin => source,
            UserRole.Teacher => source.Where(p => p.Teacher.UserId == currentUser.UserId),
            UserRole.Student => source.Where(p => p.Teacher.Students.Any(s => s.UserId == currentUser.UserId)),
            _ => source.Where(p => false)
        };

    public static FeedPost CreatePost(FeedPostAddRequest request, int teacherId, DateTime utcNow) => new()
    {
        Title = request.Title,
        Content = request.Content,
        TeacherId = teacherId,
        CreatedAt = utcNow
    };
}
