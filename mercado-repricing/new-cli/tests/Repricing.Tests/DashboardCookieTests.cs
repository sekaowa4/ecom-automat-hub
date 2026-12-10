using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Repricing.Dashboard;

namespace Repricing.Tests;

public class DashboardCookieTests
{
    [Fact]
    public async Task SavesEncryptedOverrideAndRejectsHeaderInjection()
    {
        var root=Directory.CreateTempSubdirectory();
        try
        {
            var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{{"DataDirectory",root.FullName}}).Build();
            var protector=new EphemeralDataProtectionProvider();
            using var dashboard=new UpSellerDashboard(config,protection:protector);
            await dashboard.UpdateCookieAsync("us_u=synthetic-cookie%2B123",default);
            var encrypted=await File.ReadAllTextAsync(Path.Combine(root.FullName,"dashboard-cookie.protected"));
            Assert.DoesNotContain("synthetic-cookie",encrypted);
            using var reopened=new UpSellerDashboard(config,protection:protector);
            Assert.Equal("synthetic-cookie%2B123",reopened.ReadCookie());
            await Assert.ThrowsAsync<AppException>(()=>reopened.UpdateCookieAsync("bad; other=1",default));
            Assert.Equal("synthetic-cookie%2B123",reopened.ReadCookie());
        }
        finally{root.Delete(true);}
    }
}
