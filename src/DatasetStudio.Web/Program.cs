using DatasetStudio.Application;
using DatasetStudio.Infrastructure;

namespace DatasetStudio.Web;

public partial class Program
{
    public static void Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);

        builder.Services.AddApplication();
        builder.Services.AddInfrastructure(builder.Configuration);
        builder.Services.AddControllersWithViews();

        var app = builder.Build();
        app.UseRouting();
        app.MapDefaultControllerRoute();
        app.Run();
    }
}
