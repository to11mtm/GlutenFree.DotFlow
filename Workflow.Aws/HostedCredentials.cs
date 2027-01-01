// <copyright file="HostedCredentials.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Aws;

using Amazon.Runtime;
using Amazon.Runtime.Credentials;

/// <summary>
/// The identity of the server, as the SDK finds it. It adds only messages that say what to do.
/// </summary>
internal sealed class HostedCredentials : AWSCredentials
{
    /// <inheritdoc/>
    public override ImmutableCredentials GetCredentials()
    {
        AWSCredentials found;
        try
        {
            // The SDK remembers what it found, and looks again only if nothing was found.
            found = DefaultAWSCredentialsIdentityResolver.GetCredentials();
        }
        catch (Exception ex)
        {
            throw NotFound(ex);
        }

        try
        {
            return found.GetCredentials();
        }
        catch (Exception ex)
        {
            throw Refused(ex);
        }
    }

    /// <inheritdoc/>
    public override async Task<ImmutableCredentials> GetCredentialsAsync()
    {
        AWSCredentials found;
        try
        {
            found = await DefaultAWSCredentialsIdentityResolver.GetCredentialsAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw NotFound(ex);
        }

        try
        {
            return await found.GetCredentialsAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw Refused(ex);
        }
    }

    private static AwsSignInException NotFound(Exception ex)
        => new(
            "No AWS credentials found for this server. In AWS, give the machine (EC2), task (ECS) or service account (EKS) a role. "
            + "Outside AWS, set AccessKey and SecretKey.",
            ex);

    private static AwsSignInException Refused(Exception ex)
        => new($"This server has an AWS identity, but got no credentials for it: {AwsSignInException.ReasonOf(ex)}", ex);
}
