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

    /// <summary>The <c>localStorage</c> key of the refresh token of a sign-in with an API key.</summary>
    public const string SessionKey = "dotflow.session";

    /// <summary>
    /// The <c>localStorage</c> key where older versions saved the API key itself. It is exchanged for a session, and removed, by
    /// the first request.
    /// </summary>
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

            var refresh = await storage.GetAsync(SessionKey);
            if (!string.IsNullOrWhiteSpace(refresh))
            {
                auth.SetSession(new ApiSession { RefreshToken = refresh, Saved = true });
                return;
            }

            var apiKey = await storage.GetAsync(ApiKeyKey);
            if (!string.IsNullOrWhiteSpace(apiKey))
            {
                auth.SetSession(new ApiSession { ApiKey = apiKey, Saved = true });
            }
        }
        catch (JSException)
        {
            // The browser blocks storage for this site: start without a credential, not with a blank page.
        }
    }

    /// <summary>Saves a JWT in place of whatever was saved.</summary>
    /// <param name="storage">The browser storage.</param>
    /// <param name="token">The JWT.</param>
    /// <returns>A task.</returns>
    public static async Task SaveTokenAsync(ILocalStorage storage, string token)
    {
        await ClearAsync(storage);
        await storage.SetAsync(TokenKey, token);
    }

    /// <summary>Saves a new sign-in in place of whatever was saved.</summary>
    /// <param name="storage">The browser storage.</param>
    /// <param name="session">The session.</param>
    /// <returns>A task.</returns>
    public static async Task SaveSessionAsync(ILocalStorage storage, ApiSession session)
    {
        await ClearAsync(storage);
        await storage.SetAsync(SessionKey, session.RefreshToken!);
    }

    /// <summary>
    /// Saves a renewed session, but only over the one it came from: another tab may have signed out or signed in as someone else.
    /// </summary>
    /// <param name="storage">The browser storage.</param>
    /// <param name="old">The session before.</param>
    /// <param name="renewed">The session now.</param>
    /// <returns>A task.</returns>
    public static async Task ReplaceSessionAsync(ILocalStorage storage, ApiSession old, ApiSession renewed)
    {
        try
        {
            if (await IsSavedAsync(storage, old))
            {
                await SaveSessionAsync(storage, renewed);
            }
        }
        catch (JSException)
        {
            // Storage is blocked or full. The session goes on in this tab, and the saved one stays good until it expires.
        }
    }

    /// <summary>Removes a session that has ended, unless something else was saved since.</summary>
    /// <param name="storage">The browser storage.</param>
    /// <param name="ended">The session.</param>
    /// <returns>A task.</returns>
    public static async Task ForgetSessionAsync(ILocalStorage storage, ApiSession ended)
    {
        try
        {
            if (await IsSavedAsync(storage, ended))
            {
                await ClearAsync(storage);
            }
        }
        catch (JSException)
        {
            // Nothing to remove then.
        }
    }

    /// <summary>Removes everything saved.</summary>
    /// <param name="storage">The browser storage.</param>
    /// <returns>A task.</returns>
    public static async Task ClearAsync(ILocalStorage storage)
    {
        await storage.RemoveAsync(TokenKey);
        await storage.RemoveAsync(SessionKey);
        await storage.RemoveAsync(ApiKeyKey);
    }

    private static async Task<bool> IsSavedAsync(ILocalStorage storage, ApiSession session)
    {
        if (!session.Saved)
        {
            return false;
        }

        return session.RefreshToken is { } refresh
            ? await storage.GetAsync(SessionKey) == refresh
            : await storage.GetAsync(ApiKeyKey) == session.ApiKey;
    }
}
