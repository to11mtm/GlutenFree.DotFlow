// <copyright file="SecretWebhookRegistrationRepository.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.Webhooks;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using LanguageExt;
using Microsoft.AspNetCore.DataProtection;
using Workflow.Core.Models;
using Workflow.Persistence.Abstractions;

/// <summary>
/// Wraps the persistence provider's webhook repository so signing secrets are stored encrypted with
/// Data Protection, whichever provider is used.
/// </summary>
/// <remarks>
/// A secret stored before this existed is plain text: it is read as it is, and encrypted the next time the
/// webhook is written. A secret that can't be decrypted is returned still encrypted (see
/// <see cref="IsEncrypted"/>), so that one bad row doesn't break the list, and writing the webhook back
/// doesn't lose it. It must never be used to check a signature.
/// </remarks>
public sealed class SecretWebhookRegistrationRepository : IWebhookRegistrationRepository
{
    /// <summary>The prefix of an encrypted secret. The API refuses a new secret that starts with it.</summary>
    public const string Prefix = "dp:v1:";

    private readonly IWebhookRegistrationRepository inner;
    private readonly IDataProtector protector;

    /// <summary>Initializes a new instance of the <see cref="SecretWebhookRegistrationRepository"/> class.</summary>
    /// <param name="inner">The provider's repository.</param>
    /// <param name="protection">Data Protection.</param>
    public SecretWebhookRegistrationRepository(IWebhookRegistrationRepository inner, IDataProtectionProvider protection)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(protection);
        this.inner = inner;
        this.protector = protection.CreateProtector("DotFlow.WebhookSecrets.v1");
    }

    /// <summary>Whether a secret is encrypted; on one returned by this repository, that it couldn't be decrypted.</summary>
    /// <param name="secret">The secret.</param>
    /// <returns><c>true</c> when it is ciphertext, not a usable secret.</returns>
    public static bool IsEncrypted(string secret) => secret.StartsWith(Prefix, StringComparison.Ordinal);

    /// <inheritdoc/>
    public async Task<WebhookRegistrationResult> RegisterAsync(WebhookRegistration registration, CancellationToken ct = default)
        => this.Open(await this.inner.RegisterAsync(this.Seal(registration), ct).ConfigureAwait(false));

    /// <inheritdoc/>
    public async Task<WebhookRegistrationResult> UpdateAsync(WebhookRegistration registration, CancellationToken ct = default)
        => this.Open(await this.inner.UpdateAsync(this.Seal(registration), ct).ConfigureAwait(false));

    /// <inheritdoc/>
    public Task<bool> DeleteAsync(string webhookId, CancellationToken ct = default) => this.inner.DeleteAsync(webhookId, ct);

    /// <inheritdoc/>
    public async Task<WebhookRegistration?> GetAsync(string webhookId, CancellationToken ct = default)
        => await this.inner.GetAsync(webhookId, ct).ConfigureAwait(false) is { } stored ? this.Open(stored) : null;

    /// <inheritdoc/>
    public async Task<IReadOnlyList<WebhookRegistration>> ListAsync(CancellationToken ct = default)
        => (await this.inner.ListAsync(ct).ConfigureAwait(false)).Select(this.Open).ToList();

    private WebhookRegistration Seal(WebhookRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);

        // Already encrypted: it couldn't be decrypted when it was read. Keep it, in case its key comes back.
        return registration with
        {
            SecretKey = registration.SecretKey.Map(s => IsEncrypted(s) ? s : Prefix + this.protector.Protect(s)),
        };
    }

    private WebhookRegistrationResult Open(WebhookRegistrationResult result)
        => result.Registration is null ? result : result with { Registration = this.Open(result.Registration) };

    private WebhookRegistration Open(WebhookRegistration stored)
        => stored with { SecretKey = stored.SecretKey.Map(this.Decrypt) };

    private string Decrypt(string stored)
    {
        if (!IsEncrypted(stored))
        {
            return stored;
        }

        try
        {
            return this.protector.Unprotect(stored[Prefix.Length..]);
        }
        catch (CryptographicException)
        {
            return stored;
        }
    }
}
