using NetTopologySuite.Geometries;
using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace VDCD.Entities.Entities
{
	public class Feature
	{
		public long Id { get; set; }

		public long? LayerId { get; set; }

		// JSONB
		public string Properties { get; set; }

		// Geometry
		public Geometry Geom { get; set; }
	}
}
