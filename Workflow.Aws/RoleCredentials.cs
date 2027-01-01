// <copyright file="RoleCredentials.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Aws;

using Amazon.Runtime;

/// <summary>
/// A role that another identity takes on. The SDK does the work; this adds only a message that says which role it was.
/// </summary>
internal sealed class RoleCredentials : AWSCredentials
{
    private readonly AssumeRoleAWSCredentials role;

    /// <summary>
    /// Initializes a new instance of the <see cref="RoleCredentials"/> class.
    /// </summary>
    /// <param name="source">The identity that takes on the role.</param>
    /// <param name="roleArn">The role.</param>
    /// <param name="externalId">The external id that the role's owner asks for.</param>
    public RoleCredentials(AWSCredentials source, string roleArn, string? externalId)
    {
        this.role = new AssumeRoleAWSCredentials(
            source,
            roleArn,
            AwsSignIn.RoleSessionName,
            new AssumeRoleAWSCredentialsOptions { ExternalId = externalId });
    }

    /// <inheritdoc/>
    public override ImmutableCredentials GetCredentials()
    {
        try
        {
            return this.role.GetCredentials();
        }
        catch (Exception ex)
        {
            throw this.Refused(ex);
        }
    }

    /// <inheritdoc/>
    public override async Task<ImmutableCredentials> GetCredentialsAsync()
    {
        try
        {
            return await this.role.GetCredentialsAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw this.Refused(ex);
        }
    }

    // A missing hosted identity has its own message.
    private AwsSignInException Refused(Exception ex)
    {
        for (var cause = ex; cause is not null; cause = cause.InnerException)
        {
            if (cause is AwsSignInException signIn)
            {
                return signIn;
            }
        }

        return new AwsSignInException(
            $"This server can't take on the AWS role '{this.role.RoleArn}': {AwsSignInException.ReasonOf(ex)} "
            + "If AWS refused, check that the role trusts the identity of the server, and the external id.",
            ex);
    }
}
