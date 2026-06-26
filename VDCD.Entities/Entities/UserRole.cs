using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace VDCD.Entities.Entities
{
	public class UserRole
	{
		public int Id { get; set; }
		public int UserId { get; set; }
		public string RoleName { get; set; } = null!;
		public DateTime CreatedAt { get; set; }

	}
}
