// <copyright file="AwsSignInMethod.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Aws;

/// <summary>
/// Where the rights of an AWS client come from.
/// </summary>
public enum AwsSignInMethod
{
    /// <summary>The identity of the machine, container or pod that the server runs on, found by the SDK's own search.</summary>
    Hosted,

    /// <summary>Another role, which the hosted identity takes on.</summary>
    Role,

    /// <summary>An access key and its secret key.</summary>
    Keys,
}
