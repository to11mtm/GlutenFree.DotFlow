// <copyright file="AwsSignIn.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Aws;

using System.Collections.Concurrent;
using Amazon.Runtime;

/// <summary>
/// How a client signs in to AWS. Every AWS client of DotFlow gets its credentials here:
/// <c>new AmazonS3Client(signIn.CreateCredentials(), config)</c>, and the same for SQS and SNS.
/// </summary>
/// <remarks>
/// The credentials renew themselves before they expire, so a client can live as long as the server.
/// </remarks>
public sealed class AwsSignIn
{
    /// <summary>The name that AWS logs (CloudTrail) show for what DotFlow does with a role it took on.</summary>
    public const string RoleSessionName = "DotFlow";

    private static readonly HostedCredentials Hosted = new();

    // One per role for the whole server: the S3 module makes a client for every run of a node, and each would ask AWS for the role again.
    private static readonly ConcurrentDictionary<(string RoleArn, string? ExternalId), AWSCredentials> Roles = new();

    /// <summary>Gets the way to sign in. Without it: keys if they are set, a role if one is set, otherwise hosted.</summary>
    public AwsSignInMethod? Method { get; init; }

    /// <summary>Gets the access key.</summary>
    public string? AccessKey { get; init; }

    /// <summary>Gets the secret key.</summary>
    public string? SecretKey { get; init; }

    /// <summary>Gets the ARN of the role to take on.</summary>
    public string? RoleArn { get; init; }

    /// <summary>Gets the external id that the role's owner asks for.</summary>
    public string? ExternalId { get; init; }

    /// <summary>
    /// Checks the settings and says which way they sign in.
    /// </summary>
    /// <returns>The way to sign in.</returns>
    /// <exception cref="AwsSignInException">The settings are incomplete, or contradict each other.</exception>
    public AwsSignInMethod Resolve()
    {
        var hasAccessKey = !string.IsNullOrWhiteSpace(this.AccessKey);
        var hasSecretKey = !string.IsNullOrWhiteSpace(this.SecretKey);
        var hasRole = !string.IsNullOrWhiteSpace(this.RoleArn);

        // Never the hosted identity instead: it can have other rights than the keys that were meant.
        if (hasAccessKey != hasSecretKey)
        {
            throw new AwsSignInException(
                $"{(hasAccessKey ? "AccessKey is set but SecretKey isn't" : "SecretKey is set but AccessKey isn't")}. "
                + "Set both, or neither to use the identity of the server.");
        }

        var method = this.Method
            ?? (hasAccessKey ? AwsSignInMethod.Keys : hasRole ? AwsSignInMethod.Role : AwsSignInMethod.Hosted);

        if (!Enum.IsDefined(method))
        {
            throw new AwsSignInException($"SignIn '{method}' isn't known. Use Hosted, Role or Keys.");
        }

        if (method == AwsSignInMethod.Keys && !hasAccessKey)
        {
            throw new AwsSignInException("SignIn is Keys, but AccessKey and SecretKey aren't set.");
        }

        if (method != AwsSignInMethod.Keys && hasAccessKey)
        {
            throw new AwsSignInException($"SignIn is {method}, but AccessKey and SecretKey are set. Remove them, or use Keys.");
        }

        if (method == AwsSignInMethod.Role && !hasRole)
        {
            throw new AwsSignInException("SignIn is Role, but RoleArn isn't set.");
        }

        if (method != AwsSignInMethod.Role && hasRole)
        {
            throw new AwsSignInException(
                $"RoleArn is set, but the sign-in is {method}. A role is taken on by the identity of the server: use Role without keys.");
        }

        if (!hasRole && !string.IsNullOrWhiteSpace(this.ExternalId))
        {
            throw new AwsSignInException("ExternalId is set, but RoleArn isn't.");
        }

        return method;
    }

    /// <summary>
    /// Gives the credentials for an AWS client. It doesn't call AWS: that happens at the client's first request.
    /// </summary>
    /// <returns>The credentials.</returns>
    /// <exception cref="AwsSignInException">
    /// The settings are incomplete, or contradict each other. The client's requests throw it too, when AWS gives no credentials.
    /// </exception>
    public AWSCredentials CreateCredentials()
        => this.Resolve() switch
        {
            AwsSignInMethod.Keys => new BasicAWSCredentials(this.AccessKey, this.SecretKey),
            AwsSignInMethod.Role => Roles.GetOrAdd(
                (this.RoleArn!.Trim(), string.IsNullOrWhiteSpace(this.ExternalId) ? null : this.ExternalId.Trim()),
                static role => new RoleCredentials(Hosted, role.RoleArn, role.ExternalId)),
            _ => Hosted,
        };
}
