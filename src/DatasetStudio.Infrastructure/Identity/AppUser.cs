using Microsoft.AspNetCore.Identity;

namespace DatasetStudio.Infrastructure.Identity;

public class AppUser : IdentityUser<Guid>
{
    public string DisplayName { get; set; } = string.Empty;
    public string PreferredCulture { get; set; } = "tr";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public static class AppRoles
{
    public const string Admin = "Admin";
    public const string User = "User";
}
