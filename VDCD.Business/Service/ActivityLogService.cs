using System;
using System.Threading.Tasks;
using VDCD.Business.IService;
using VDCD.Entities.Entities;
using VDCD.DataAccess;

namespace VDCD.Business.Service
{
	public class ActivityLogService : IActivityLogService
	{
		private readonly AppDbContext _context;

		public ActivityLogService(AppDbContext context)
		{
			_context = context;
		}

		public async Task LogAsync(int? userId,
								   string action,
								   string? entityName = null,
								   string? entityId = null,
								   string? description = null,
								   string? ipAddress = null,
								   string? userAgent = null)
		{
			if (string.IsNullOrWhiteSpace(action))
				throw new ArgumentException("action is required", nameof(action));

			var log = new ActivityLog
			{
				UserId = userId,
				Action = action,
				EntityName = entityName,
				EntityId = entityId,
				Description = description,
				IpAddress = ipAddress,
				UserAgent = userAgent,
				CreatedAt = DateTime.UtcNow
			};

			_context.Set<ActivityLog>().Add(log);
			await _context.SaveChangesAsync();
		}
	}
}