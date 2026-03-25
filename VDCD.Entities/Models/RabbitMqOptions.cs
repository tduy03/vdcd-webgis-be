using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace VDCD.Entities.Models
{
	public class RabbitMqOptions
	{
		public string Host { get; set; }
		public int Port { get; set; }
		public string User { get; set; }
		public string Password { get; set; }
		public string VirtualHost { get; set; }
		public string Queue { get; set; } = "gdal-jobs";
	}
}
