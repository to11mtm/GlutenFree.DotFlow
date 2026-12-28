// <copyright file="ServerKeys.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Api;

using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Processes.Store;

/// <summary>
/// Keeps the server's keys in the database, so that they survive a restart and all servers have the same. Who can read the database can
/// decrypt what is in it; the encryption is for copies, lists and logs.
/// </summary>
internal sealed class ServerKeys(SystemStore store) : IXmlRepository
{
    // The interface has no asynchronous way, and it is called once at the start and then rarely.
    public IReadOnlyCollection<XElement> GetAllElements() => [.. store.ServerKeysAsync().GetAwaiter().GetResult().Select(XElement.Parse)];

    public void StoreElement(XElement element, string friendlyName) => store.AddServerKeyAsync(friendlyName, element.ToString(SaveOptions.DisableFormatting)).GetAwaiter().GetResult();
}

/// <summary>Encrypts the addresses that answers go to. Who has such an address can answer.</summary>
internal sealed class AnswerAddresses(IDataProtectionProvider protection)
{
    private readonly IDataProtector protector = protection.CreateProtector("Processes.AnswerAddress.v1");

    public string Protect(string address) => this.protector.Protect(address);

    public string Read(string text) => this.protector.Unprotect(text);
}
