using System;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;

namespace Crimson.Providers.Ubisoft;

internal static class UbisoftStoreWebIntegration
{
    public static async Task ApplyAsync(CoreWebView2 webView)
    {
        await webView.AddScriptToExecuteOnDocumentCreatedAsync(UbisoftStoreWebScript.Script);
    }
}
