using System.ComponentModel.DataAnnotations;

namespace DatasetStudio.Web.ViewModels;

public sealed class LoginViewModel
{
    [Required(ErrorMessage = "account.validation.required")]
    public string EmailOrUsername { get; set; } = string.Empty;

    [Required(ErrorMessage = "account.validation.required")]
    [DataType(DataType.Password)]
    public string Password { get; set; } = string.Empty;

    public bool RememberMe { get; set; }

    public string? ReturnUrl { get; set; }
}

public sealed class RegisterViewModel
{
    [Required(ErrorMessage = "account.validation.required")]
    [StringLength(150)]
    public string DisplayName { get; set; } = string.Empty;

    [Required(ErrorMessage = "account.validation.required")]
    [EmailAddress(ErrorMessage = "account.validation.email")]
    [StringLength(256)]
    public string Email { get; set; } = string.Empty;

    [Required(ErrorMessage = "account.validation.required")]
    [StringLength(128, MinimumLength = 8, ErrorMessage = "account.validation.passwordLength")]
    [DataType(DataType.Password)]
    public string Password { get; set; } = string.Empty;

    [Required(ErrorMessage = "account.validation.required")]
    [Compare(nameof(Password), ErrorMessage = "account.validation.passwordMismatch")]
    [DataType(DataType.Password)]
    public string ConfirmPassword { get; set; } = string.Empty;

    public bool IsFirstUser { get; set; }
}

public sealed class ProfileViewModel
{
    [Required(ErrorMessage = "account.validation.required")]
    [StringLength(150)]
    public string DisplayName { get; set; } = string.Empty;

    public string Email { get; set; } = string.Empty;

    public string UserName { get; set; } = string.Empty;

    [Required]
    public string PreferredCulture { get; set; } = "tr";

    public IReadOnlyList<string> Roles { get; set; } = [];

    public DateTimeOffset CreatedAt { get; set; }

    public ChangePasswordViewModel ChangePassword { get; set; } = new();
}

public sealed class ChangePasswordViewModel
{
    [Required(ErrorMessage = "account.validation.required")]
    [DataType(DataType.Password)]
    public string CurrentPassword { get; set; } = string.Empty;

    [Required(ErrorMessage = "account.validation.required")]
    [StringLength(128, MinimumLength = 8, ErrorMessage = "account.validation.passwordLength")]
    [DataType(DataType.Password)]
    public string NewPassword { get; set; } = string.Empty;

    [Required(ErrorMessage = "account.validation.required")]
    [Compare(nameof(NewPassword), ErrorMessage = "account.validation.passwordMismatch")]
    [DataType(DataType.Password)]
    public string ConfirmNewPassword { get; set; } = string.Empty;
}
