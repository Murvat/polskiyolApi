public class FeedPostResponse
{
    public int Id { get; set; }
    public int TeacherId { get; set; }

    public string Title { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;

    public string? PostImageKey { get; set; }
    public DateTime CreatedAt { get; set; }

    public static FeedPostResponse FromFeedPost(FeedPost post)
    {
        return new FeedPostResponse
        {
            Id = post.Id,
            TeacherId = post.TeacherId,
            Title = post.Title,
            Content = post.Content,
            PostImageKey = post.PostImageKey,
            // SQL Server datetime2 preserves the UTC value but does not store its kind.
            CreatedAt = DateTime.SpecifyKind(post.CreatedAt, DateTimeKind.Utc)
        };
    }
}
