// <copyright file="SavedCredential.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.UI.Client.Services;

using System.Threading.Tasks;
using Microsoft.JSInterop;
using Workflow.UI.Client.Api;

/// <summary>
/// The credential kept in <c>localStorage</c> by "Remember on this device". <c>Program.cs</c>
/// restores it before the first component renders, so no page has to do it before its requests.
/// </summary>
public static class SavedCredential
{
    /// <summary>The <c>localStorage</c> key of a saved JWT.</summary>
    public const string TokenKey = "dotflow.token";

    /// <summary>The <c>localStorage</c> key of a saved API key.</summary>
    public const string ApiKeyKey = "dotflow.apikey";

    /// <summary>
    /// Puts the saved credential into <paramref name="auth"/>. A credential already in use stays:
    /// it can be a newer one that the user chose not to save.
    /// </summary>
    /// <param name="auth">The auth state to fill.</param>
    /// <param name="storage">The browser storage.</param>
    /// <returns>A task.</returns>
    public static async Task RestoreAsync(AuthState auth, ILocalStorage storage)
    {
        if (auth.HasCredential)
        {
            return;
        }

        try
        {
            var token = await storage.GetAsync(TokenKey);
            if (!string.IsNullOrWhiteSpace(token))
            {
                auth.SetToken(token);
                return;
            }

            var apiKey = await storage.GetAsync(ApiKeyKey);
            if (!string.IsNullOrWhiteSpace(apiKey))
            {
                auth.SetApiKey(apiKey);
            }
        }
        catch (JSException)
        {
            // The browser blocks storage for this site: start without a credential, not with a blank page.
        }
    }
}
