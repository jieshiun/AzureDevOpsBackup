using Microsoft.AspNetCore.Mvc;

namespace AzureDevOpsBackup.Controllers;

public sealed class HomeController : Controller
{
    [HttpGet("/")]
    public IActionResult Index() => View();
}

