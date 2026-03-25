using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace VDCD.Entities.Entities
{
	public class Project
	{
		public long Id { get; set; }

		public string Name { get; set; }

		public string Description { get; set; }

		public string Status { get; set; } = "active";

		public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
	}
}
