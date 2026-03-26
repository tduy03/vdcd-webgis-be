using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace VDCD.Entities.DTO.Request
{
	/*public class GeoserverLayerResponseDto
	{
		public string Id { get; set; }
		public string ResourceTypeCode { get; set; } // "PC", "TRUC_GIAO", "VECTOR"
		public string ResourceTypeName { get; set; } // "Pointcloud", "Ảnh trực giao", "Lớp vector"
		public string Size { get; set; }
		public string Status { get; set; } = "FINISHED";
		public DateTime CreatedAt { get; set; }
		public string CreatedBy { get; set; } = "system";
		public DateTime UpdatedAt { get; set; }
		public string UpdatedBy { get; set; } = "system";
		public double[] Bounds { get; set; } // [minY, minX, maxY, maxX]
		public double[] Center { get; set; } // [lat, lon]
		public int MinZoom { get; set; }
		public int MaxZoom { get; set; }
		public string FileName { get; set; }
		public string Description { get; set; }
		public string Url { get; set; } // WMS URL
		public string PathSegment { get; set; } // Tile template
		public string Proj4 { get; set; }
	}*/
	public class GeoserverLayerResponseDto
	{
		public string Id { get; set; }
		public string? Name { get; set; }
		public string? LayerType { get; set; }
		public string? ResourceTypeCode { get; set; }
		public string? ResourceTypeName { get; set; }
		public string? Size { get; set; }
		public string? Status { get; set; }
		public DateTime CreatedAt { get; set; }
		public string? CreatedBy { get; set; }
		public DateTime UpdatedAt { get; set; }
		public string? UpdatedBy { get; set; }
		public double[]? Bounds { get; set; }
		public double[]? Center { get; set; }
		public int MinZoom { get; set; }
		public int MaxZoom { get; set; }
		public string? FileName { get; set; }
		public string? Description { get; set; }
		public string? Url { get; set; }
		public string? PathSegment { get; set; }
		public string? Proj4 { get; set; }

		// 🔥 THÊM GWC INFO
		public GwcInfoDto GwcInfo { get; set; }
	}
	// Tile info cho frontend
	public class TileInfoDto
	{
		public long LayerId { get; set; }
		public string LayerName { get; set; }
		public string Workspace { get; set; }
		public string GeoserverLayer { get; set; }
		public string WmsUrl { get; set; }
		public string WfsUrl { get; set; }
		public string TileUrl { get; set; } // WMTS URL with {z}/{x}/{y}
		public double[] Bounds { get; set; }
		public int MinZoom { get; set; }
		public int MaxZoom { get; set; }
	}
	public class GwcInfoDto
	{
		public bool Enabled { get; set; }
		public string Message { get; set; }
		public string LayerName { get; set; }
		public string WmtsGetCapabilitiesUrl { get; set; }
		public string WmtsTileUrl { get; set; }
		public string TmsTileUrl { get; set; }
		public string WmtsRestTileUrl { get; set; }
		public List<int> CachedZoomLevels { get; set; } = new List<int>();
		public int EstimatedTileCount { get; set; }
		public string CacheStatus { get; set; }
		public string[] AvailableGridSets { get; set; }
		public string[] Formats { get; set; }
	}
}
