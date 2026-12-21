using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using WebApi.Authentication;

namespace WebApi.Pages.Account;

public sealed class LogoutModel(SessionAccess sessions) : PageModel
{
    public async Task<IActionResult> OnPostAsync()
    {
        await sessions.EndAsync(HttpContext, HttpContext.RequestAborted);
        return RedirectToPage("/Account/Login");
    }

    public async Task<IActionResult> OnPostAllAsync()
    {
        await sessions.EndAllAsync(HttpContext, HttpContext.RequestAborted);
        return RedirectToPage("/Account/Login");
    }
}
