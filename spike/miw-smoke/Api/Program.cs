using Microsoft.Identity.Web;

var builder = WebApplication.CreateBuilder(args);

// The whole spike: stock M.I.W. configuration, no TokenValidationParameters tweaks.
builder.Services.AddAuthentication("Bearer")
    .AddMicrosoftIdentityWebApi(builder.Configuration.GetSection("AzureAd"));
builder.Services.AddAuthorization();

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/whoami", (HttpContext ctx) => ctx.User.Claims.Select(c => new { c.Type, c.Value }))
   .RequireAuthorization();

app.Run();

public partial class Program;
