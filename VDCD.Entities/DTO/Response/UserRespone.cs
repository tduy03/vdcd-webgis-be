using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace VDCD.Entities.DTO.Response
{
	public class UserRespone
	{
		public int Id { get; set; } = 0;
		public string? Username { get; set; } // required for create
		public string? Password { get; set; } // plain password for set/update
		public string? Email { get; set; }
		public string? FullName { get; set; }
		public string? Phone { get; set; }
		public int Status { get; set; } = 1;
		public List<string>? RoleNames { get; set; } // for assigning role to user
	}
}
