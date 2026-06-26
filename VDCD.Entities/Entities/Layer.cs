using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace VDCD.Entities.Entities
{
	public class Layer
	{
		public long Id { get; set; }
		public long? ProjectId { get; set; }
		public long? FileId { get; set; }
		public string? Name { get; set; }
		public string? GeomType { get; set; }
		public string? Description { get; set; }
		public string? LayerType { get; set; } // vector / raster
		public string Srs { get; set; } = "EPSG:4326";
		public string? FilePath { get; set; }
		public string? Metadata { get; set; }
		public string? Status { get; set; }
	}
}
