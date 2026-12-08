using System;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;

namespace Crimson.Providers.Ubisoft;

/// <summary>Hides storefront chrome that doesn't apply inside Crimson: Crimson is itself the launcher,
/// so prompting the user to download Ubisoft Connect is pointless here.</summary>
internal static class UbisoftStoreWebIntegration
{
    private const string Script = """
        (() => {
            const css = `
                a.c-udsbutton--secondary-quiet.c-common-header__download.c-common-header__item {
                    display: none !important;
                }
            `;

            const initialize = () => {
                if (!document.documentElement) {
                    setTimeout(initialize, 0);
                    return;
                }

                const style = document.createElement('style');
                style.textContent = css;
                (document.head ?? document.documentElement).appendChild(style);
            };

            initialize();
        })();
        """;

    public static async Task ApplyAsync(CoreWebView2 webView)
    {
        await webView.AddScriptToExecuteOnDocumentCreatedAsync(Script);
    }
}
