using NetTopologySuite;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Implementation;
using NetTopologySuite.Geometries.Utilities;
using NetTopologySuite.IO;
using ProjNet.CoordinateSystems;
using ProjNet.CoordinateSystems.Transformations;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace VDCD.Worker
{
	public static class GeometryHelper
	{
		public static Geometry ForceTo3D(Geometry geom, int targetSrid)
		{
			if (geom == null) return null;

			if (geom.IsEmpty)
			{
				var factory = new NetTopologySuite.Geometries.GeometryFactory(new PrecisionModel(), targetSrid);
				if (geom is Point)
					return factory.CreatePoint((Coordinate)null);
				else if (geom is LineString)
					return factory.CreateLineString(new Coordinate[0]);
				else if (geom is Polygon)
					return factory.CreatePolygon((LinearRing)null);
				else
					return geom;
			}

			// Kiểm tra nếu đã có Z coordinate
			if (HasZCoordinate(geom))
			{
				geom.SRID = targetSrid;
				return geom;
			}

			try
			{
				var result = AddZToGeometry(geom);
				result.SRID = targetSrid;
				return result;
			}
			catch (Exception ex)
			{
				Console.WriteLine($"   ❌ ForceTo3D error: {ex.Message}");
				geom.SRID = targetSrid;
				return geom;
			}
		}

		private static bool HasZCoordinate(Geometry geom)
		{
			if (geom == null) return false;

			foreach (var c in geom.Coordinates)
			{
				if (!double.IsNaN(c.Z))
					return true;
			}
			return false;
		}

		private static Geometry AddZToGeometry(Geometry geom)
		{
			var factory = new NetTopologySuite.Geometries.GeometryFactory(new PrecisionModel(), geom.SRID);

			if (geom is Point point)
			{
				var coord = point.Coordinate;
				// Sử dụng CoordinateZ thay vì Coordinate
				var newCoord = new NetTopologySuite.Geometries.CoordinateZ(coord.X, coord.Y, 0);
				return factory.CreatePoint(newCoord);
			}
			else if (geom is LineString lineString)
			{
				var coords = new Coordinate[lineString.NumPoints];
				for (int i = 0; i < lineString.NumPoints; i++)
				{
					var c = lineString.GetCoordinateN(i);
					coords[i] = new NetTopologySuite.Geometries.CoordinateZ(c.X, c.Y, 0);
				}
				return factory.CreateLineString(coords);
			}
			else if (geom is Polygon polygon)
			{
				var rings = new List<LinearRing>();

				// Exterior ring
				var exteriorRing = polygon.ExteriorRing;
				var exteriorCoords = new Coordinate[exteriorRing.NumPoints];
				for (int i = 0; i < exteriorRing.NumPoints; i++)
				{
					var c = exteriorRing.GetCoordinateN(i);
					exteriorCoords[i] = new NetTopologySuite.Geometries.CoordinateZ(c.X, c.Y, 0);
				}
				rings.Add(factory.CreateLinearRing(exteriorCoords));

				// Interior rings
				for (int i = 0; i < polygon.NumInteriorRings; i++)
				{
					var interiorRing = polygon.GetInteriorRingN(i);
					var interiorCoords = new Coordinate[interiorRing.NumPoints];
					for (int j = 0; j < interiorRing.NumPoints; j++)
					{
						var c = interiorRing.GetCoordinateN(j);
						interiorCoords[j] = new NetTopologySuite.Geometries.CoordinateZ(c.X, c.Y, 0);
					}
					rings.Add(factory.CreateLinearRing(interiorCoords));
				}

				return factory.CreatePolygon(rings[0], rings.Skip(1).ToArray());
			}
			else if (geom is MultiLineString multiLineString)
			{
				var lines = new LineString[multiLineString.NumGeometries];
				for (int i = 0; i < multiLineString.NumGeometries; i++)
				{
					var lineGeom = (LineString)multiLineString.GetGeometryN(i);
					var coords = new Coordinate[lineGeom.NumPoints];
					for (int j = 0; j < lineGeom.NumPoints; j++)
					{
						var c = lineGeom.GetCoordinateN(j);
						coords[j] = new NetTopologySuite.Geometries.CoordinateZ(c.X, c.Y, 0);
					}
					lines[i] = factory.CreateLineString(coords);
				}
				return factory.CreateMultiLineString(lines);
			}
			else if (geom is MultiPolygon multiPolygon)
			{
				var polygons = new Polygon[multiPolygon.NumGeometries];
				for (int i = 0; i < multiPolygon.NumGeometries; i++)
				{
					polygons[i] = (Polygon)AddZToGeometry(multiPolygon.GetGeometryN(i));
				}
				return factory.CreateMultiPolygon(polygons);
			}
			else if (geom is GeometryCollection collection)
			{
				var geometries = new Geometry[collection.NumGeometries];
				for (int i = 0; i < collection.NumGeometries; i++)
				{
					geometries[i] = AddZToGeometry(collection.GetGeometryN(i));
				}
				return factory.CreateGeometryCollection(geometries);
			}

			return geom;
		}

		public static Geometry RemoveM(Geometry geom, int targetSrid)
		{
			if (geom == null) return null;

			var wkt = geom.ToText();
			if (!wkt.Contains(" M") && !wkt.Contains("ZM"))
			{
				geom.SRID = targetSrid;
				return geom;
			}

			var factory = new NetTopologySuite.Geometries.GeometryFactory(new PrecisionModel(), targetSrid);

			if (geom is Point point)
			{
				var coord = point.Coordinate;
				var newCoord = new NetTopologySuite.Geometries.CoordinateZ(coord.X, coord.Y, double.IsNaN(coord.Z) ? 0 : coord.Z);
				return factory.CreatePoint(newCoord);
			}
			else if (geom is LineString lineString)
			{
				var coords = new Coordinate[lineString.NumPoints];
				for (int i = 0; i < lineString.NumPoints; i++)
				{
					var c = lineString.GetCoordinateN(i);
					coords[i] = new NetTopologySuite.Geometries.CoordinateZ(c.X, c.Y, double.IsNaN(c.Z) ? 0 : c.Z);
				}
				return factory.CreateLineString(coords);
			}
			else if (geom is Polygon polygon)
			{
				var rings = new List<LinearRing>();

				var exteriorRing = polygon.ExteriorRing;
				var exteriorCoords = new Coordinate[exteriorRing.NumPoints];
				for (int i = 0; i < exteriorRing.NumPoints; i++)
				{
					var c = exteriorRing.GetCoordinateN(i);
					exteriorCoords[i] = new NetTopologySuite.Geometries.CoordinateZ(c.X, c.Y, double.IsNaN(c.Z) ? 0 : c.Z);
				}
				rings.Add(factory.CreateLinearRing(exteriorCoords));

				for (int i = 0; i < polygon.NumInteriorRings; i++)
				{
					var interiorRing = polygon.GetInteriorRingN(i);
					var interiorCoords = new Coordinate[interiorRing.NumPoints];
					for (int j = 0; j < interiorRing.NumPoints; j++)
					{
						var c = interiorRing.GetCoordinateN(j);
						interiorCoords[j] = new NetTopologySuite.Geometries.CoordinateZ(c.X, c.Y, double.IsNaN(c.Z) ? 0 : c.Z);
					}
					rings.Add(factory.CreateLinearRing(interiorCoords));
				}

				return factory.CreatePolygon(rings[0], rings.Skip(1).ToArray());
			}
			else if (geom is MultiLineString multiLineString)
			{
				var lines = new LineString[multiLineString.NumGeometries];
				for (int i = 0; i < multiLineString.NumGeometries; i++)
				{
					var lineGeom = (LineString)multiLineString.GetGeometryN(i);
					var coords = new Coordinate[lineGeom.NumPoints];
					for (int j = 0; j < lineGeom.NumPoints; j++)
					{
						var c = lineGeom.GetCoordinateN(j);
						coords[j] = new NetTopologySuite.Geometries.CoordinateZ(c.X, c.Y, double.IsNaN(c.Z) ? 0 : c.Z);
					}
					lines[i] = factory.CreateLineString(coords);
				}
				return factory.CreateMultiLineString(lines);
			}
			else if (geom is MultiPolygon multiPolygon)
			{
				var polygons = new Polygon[multiPolygon.NumGeometries];
				for (int i = 0; i < multiPolygon.NumGeometries; i++)
				{
					polygons[i] = (Polygon)RemoveM(multiPolygon.GetGeometryN(i), targetSrid);
				}
				return factory.CreateMultiPolygon(polygons);
			}

			geom.SRID = targetSrid;
			return geom;
		}
	}
}