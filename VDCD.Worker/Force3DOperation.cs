using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Utilities;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace VDCD.Worker
{
	public class Force3DOperation : GeometryEditor.CoordinateOperation
	{
		public override Coordinate[] Edit(Coordinate[] coordinates, Geometry geometry)
		{
			var result = new Coordinate[coordinates.Length];

			for (int i = 0; i < coordinates.Length; i++)
			{
				var c = coordinates[i];

				double z = double.IsNaN(c.Z) ? 0 : c.Z;

				// 🔥 Luôn tạo XYZ → không có M
				result[i] = new CoordinateZ(c.X, c.Y, z);
			}

			return result;
		}
	}
}
