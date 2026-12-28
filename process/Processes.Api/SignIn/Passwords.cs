// <copyright file="Passwords.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Api.SignIn;

using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Processes.Core;
using Processes.Store;

/// <summary>Accounts with a password, for those without another way to sign in.</summary>
internal sealed partial class Passwords(SignInStore store, Settings settings, TimeProvider time)
{
    public const int Shortest = 12;
    public const int Longest = 200;

    // PBKDF2 with SHA-512; the number of rounds is what OWASP recommends for it.
    private readonly PasswordHasher<object> hasher = new(Options.Create(new PasswordHasherOptions { IterationCount = 210_000 }));
    private string? nobody;

    /// <summary>Says what is wrong with a name for an account.</summary>
    /// <param name="id">The name.</param>
    /// <returns>Whether it can be used.</returns>
    public static bool IsName(string id) => NamePattern().IsMatch(id);

    /// <summary>Says what is wrong with a new password.</summary>
    /// <param name="id">Whose it is.</param>
    /// <param name="password">The password.</param>
    /// <returns>What; <c>null</c>: it is fine.</returns>
    public static string? ProblemOf(string id, string password)
        => password.Length < Shortest ? $"A password needs at least {Shortest} characters. A few words are easy to remember."
            : password.Length > Longest ? $"A password can have {Longest} characters."
            : password.Contains(id, StringComparison.OrdinalIgnoreCase) && id.Length > 3 ? "The password contains the name of the account."
            : new System.Collections.Generic.HashSet<char>(password).Count < 5 ? "The password has too few different characters."
            : null;

    public string Hash(string password) => this.hasher.HashPassword(this, password);

    /// <summary>Checks a name and a password.</summary>
    /// <param name="id">The name.</param>
    /// <param name="password">The password.</param>
    /// <param name="replaceWith">A new password to keep if the old one is right.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Who; <c>null</c>: wrong, or there is no such account, or it has a pause. Which of them, nobody is told.</returns>
    public async Task<PersonRef?> CheckAsync(string id, string password, string? replaceWith, CancellationToken ct)
    {
        id = id.Trim().ToLowerInvariant();
        var hash = IsName(id) && password.Length <= Longest ? await store.BeginTryAsync(settings.Tenant, id, time.GetUtcNow(), ct) : null;

        // Without an account the same work is done, so that the time doesn't tell which names exist.
        var result = this.hasher.VerifyHashedPassword(this, hash ?? (this.nobody ??= this.Hash("nobody has this password")), password.Length <= Longest ? password : string.Empty);
        if (hash is null || result == PasswordVerificationResult.Failed)
        {
            return null;
        }

        var better = replaceWith is not null ? this.Hash(replaceWith) : result == PasswordVerificationResult.SuccessRehashNeeded ? this.Hash(password) : null;
        return await store.PasswordWasRightAsync(settings.Tenant, id, hash, better, ct) ? new PersonRef(SignInStore.Local, id) : null;
    }

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9._@-]{0,99}\z", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();
}
