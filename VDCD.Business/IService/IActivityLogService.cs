using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace VDCD.Business.IService
{
	public interface IActivityLogService
	{
		Task LogAsync(int? userId,
					  string action,
					  string? entityName = null,
					  string? entityId = null,
					  string? description = null,
					  string? ipAddress = null,
					  string? userAgent = null);
	}
}
