using Microsoft.EntityFrameworkCore;

namespace AuthCenter.Infrastructure.Persistence;

internal static class ApprovalDeviceRemoval
{
    /// <summary>
    /// Marks the user's linked phones for removal with the caller's next save: they only complement
    /// two-step verification, so they go when it does.
    /// </summary>
    public static async Task RemoveApprovalDevicesAsync(this AuthCenterDbContext db, Guid userId, CancellationToken ct) =>
        db.UserApprovalDevices.RemoveRange(await db.UserApprovalDevices.Where(device => device.UserId == userId).ToListAsync(ct));
}
