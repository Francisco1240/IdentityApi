using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using WebApi.Authentication;

namespace WebApi.Pages.Account;

public sealed class IndexModel(SessionAccess sessions) : PageModel
{
    public string? Address { get; private set; }
    public async Task<IActionResult> OnGetAsync()
    {
        if (await sessions.CurrentAsync(User) is not { } user) return LocalRedirect("/account/login");
        Address = user.Email;
        return Page();
    }
}
