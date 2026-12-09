using System;
using System.Collections.Generic;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.Waveform;

/// <summary>
/// What differs between the Jellyfin versions the one DLL runs on, reached by reflection, since a
/// call compiled against one side of a change is missing on the other.
/// </summary>
internal static class JellyfinCompat
{
    /// <summary>
    /// Lists the server's users. Jellyfin 10.11.9 turned <c>IUserManager.Users { get; }</c> into
    /// <c>GetUsers()</c> (IUserManager.cs:28 at v10.11.8 and v10.11.9), which 12.x keeps.
    /// </summary>
    /// <param name="users">The user manager.</param>
    /// <returns>The users.</returns>
    internal static IEnumerable<User> Users(IUserManager users) =>
        (IEnumerable<User>)(typeof(IUserManager).GetMethod("GetUsers", Type.EmptyTypes)?.Invoke(users, null)
            ?? typeof(IUserManager).GetProperty("Users")?.GetValue(users)
            ?? throw new MissingMemberException(nameof(IUserManager), "GetUsers"));
}
