namespace ConexyAI.Entity;

/// <summary>Short-lived, one-use signup after verified OAuth; it is not an account or a session.</summary>
public class GitHubSignupTicketEntity
{
    public string CodeHash { get; set; } = null!;
    public string ProtectedProfile { get; set; } = null!;
    public DateTime ExpiresAt { get; set; }
}
