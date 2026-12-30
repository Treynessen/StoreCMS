using System.Linq;
using Microsoft.EntityFrameworkCore;
using Treynessen.Database.Context;
using Treynessen.Database.Entities;

namespace Treynessen.Database.Backup;

internal static class DatabaseBackupAccess
{
    internal static bool IsSystemUser(CMSDatabase db, User user)
    {
        if (user == null || user.RequirePasswordChange) return false;
        var markers = db.SecurityInstallation.AsNoTracking().Take(2).ToArray();
        return markers.Length == 1 && markers[0].ID == 0 && markers[0].SchemaVersion == 3 &&
            markers[0].LegacyPasswordResetCompleted && markers[0].SystemUserId == user.ID;
    }
}
