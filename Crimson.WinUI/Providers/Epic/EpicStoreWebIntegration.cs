using System.Threading.Tasks;
using System;
using Crimson.Views;
using Microsoft.Web.WebView2.Core;

namespace Crimson.Providers.Epic;

internal static class EpicStoreWebIntegration
{
    public static async Task ApplyAsync(CoreWebView2 webView)
    {
        await webView.AddScriptToExecuteOnDocumentCreatedAsync(Core.StoreWebScript.Script);
    }
}
