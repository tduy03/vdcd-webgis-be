using Microsoft.AspNetCore.Mvc;
using Microsoft.CodeAnalysis;
using System.Text.Json;
using System.Text.RegularExpressions;
using VDCD.Business.IService;
using VDCD.DataAccess;
using VDCD.Entities.DTO.Request;
using VDCD.Entities.Entities;

namespace VDCD.Controllers
{
	[ApiController]
	[Route("api/[controller]")]
	public class GeoserverController : Controller
	{
		private readonly IGeoserverService _geoserverService;
		private readonly ILogger<GeoserverController> _logger;
		private readonly IRepository<Layer> _layerRepository;
		private readonly string _geoserverUrl;
		public GeoserverController(IGeoserverService geoserverService, ILogger<GeoserverController> logger,IRepository<Layer> repository, IConfiguration configuration)
		{
			_geoserverService = geoserverService;
			_logger = logger;
			_layerRepository = repository;
			_geoserverUrl = configuration["Geoserver:Url"] ?? "http://vddc-geoserver:8081/geoserver";
		}

		[HttpGet("status")]
		public async Task<ActionResult> GetStatus()
		{
			var isConnected = await _geoserverService.TestConnectionAsync();
			return Ok(new
			{
				connected = isConnected,
				message = isConnected ? "Connected to GeoServer" : "Cannot connect to GeoServer"
			});
		}

		// POST: api/geoserver/layer/{layerId}/publish
		[HttpPost("layer/{layerId}/publish")]
		public async Task<ActionResult> PublishLayer(long layerId)
		{
			var result = await _geoserverService.PublishLayerAsync(layerId);
			if (result)
			{
				var layerInfo = await _geoserverService.GetLayerDetailAsync(layerId);
				return Ok(new
				{
					message = "Layer published successfully",
					layer = layerInfo
				});
			}
			return StatusCode(500, new { error = "Failed to publish layer" });
		}

		// POST: api/geoserver/layer/{layerId}/unpublish
		[HttpPost("layer/{layerId}/unpublish")]
		public async Task<ActionResult> UnpublishLayer(long layerId)
		{
			var result = await _geoserverService.UnpublishLayerAsync(layerId);
			if (result)
				return Ok(new { message = "Layer unpublished successfully" });
			return StatusCode(500, new { error = "Failed to unpublish layer" });
		}

		// GET: api/geoserver/layer/{layerId}/tiles
		[HttpGet("layer/{layerId}/tiles")]
		public async Task<ActionResult<TileInfoDto>> GetLayerTileInfo(long layerId)
		{
			var tileInfo = await _geoserverService.GetTileInfoAsync(layerId);
			if (tileInfo == null)
				return NotFound(new { error = "Layer not published" });
			return Ok(tileInfo);
		}

		// GET: api/geoserver/layer/{layerId}
		[HttpGet("layer/{layerId}")]
		public async Task<ActionResult<GeoserverLayerResponseDto>> GetLayerDetail(long layerId)
		{
			var layer = await _geoserverService.GetLayerDetailAsync(layerId);
			if (layer == null)
				return NotFound();
			return Ok(layer);
		}

		// GET: api/geoserver/layers
		[HttpGet("layers")]
		public async Task<ActionResult<List<GeoserverLayerResponseDto>>> GetPublishedLayers()
		{
			var layers = await _geoserverService.GetPublishedLayersAsync();
			return Ok(layers);
		}

		// GET: api/geoserver/layers/format-map - API chính trả dữ liệu giống ảnh
		[HttpGet("layers/format-map")]
		public async Task<ActionResult<List<GeoserverLayerResponseDto>>> GetLayersInMapFormat()
		{
			var layers = await _geoserverService.GetPublishedLayersAsync();
			return Ok(layers);
		}
		// Thêm vào FilesController hoặc tạo controller riêng
		[HttpGet("layers/{layerId}/info")]
		public async Task<IActionResult> GetLayerInfo(long layerId)
		{
			var layer = _layerRepository.Get(layerId);
			if (layer == null) return NotFound();

			var metadata = new Dictionary<string, object>();
			if (!string.IsNullOrEmpty(layer.Metadata))
			{
				metadata = JsonSerializer.Deserialize<Dictionary<string, object>>(layer.Metadata);
			}

			var wmsUrl = $"{_geoserverUrl}/ne/wms?service=WMS&version=1.1.1&request=GetMap&layers=ne:{layer.Name}&format=image/png";

			var bounds = new double[] { 0, 0, 0, 0 };
			if (metadata.ContainsKey("minX") && metadata.ContainsKey("maxX") &&
				metadata.ContainsKey("minY") && metadata.ContainsKey("maxY"))
			{
				try
				{
					bounds = new double[]
					{
				GetDoubleValue(metadata["minX"]),
				GetDoubleValue(metadata["minY"]),
				GetDoubleValue(metadata["maxX"]),
				GetDoubleValue(metadata["maxY"])
					};
				}
				catch (Exception ex)
				{
					// Log lỗi nếu cần
					Console.WriteLine($"Error parsing bounds: {ex.Message}");
				}
			}

			return Ok(new
			{
				layer.Id,
				layer.Name,
				layer.LayerType,
				layer.Description,
				wmsUrl,
				bounds,
				metadata
			});
		}

		private double GetDoubleValue(object value)
		{
			if (value is JsonElement jsonElement)
			{
				return jsonElement.GetDouble();
			}

			return Convert.ToDouble(value);
		}
		// Trong Controller
		[HttpPost("seed/{layerId}")]
		public async Task<IActionResult> SeedCache(long layerId, int minZoom = 0, int maxZoom = 12)
		{
			// Lấy layer từ database để biết tên đúng
			var layer = _layerRepository.Get(false, x => x.Id == layerId);
			if (layer == null)
				return NotFound(new { message = "Layer not found" });

			// 1. Áp dụng style xóa nền trắng
			/*var styleApplied = await _geoserverService.RemoveWhiteBackgroundAsync(layerId);

			if (!styleApplied)
			{
				return BadRequest(new { message = "Failed to apply transparent style" });
			}*/

			// 2. Seed cache (trong SeedCacheAsync đã có xử lý tên layer đúng)
			var result = await _geoserverService.SeedCacheAsync(layerId, minZoom, maxZoom);

			if (result)
				return Ok(new { message = "Seed started with transparent style" });

			return BadRequest(new { message = "Seed failed" });
		}
		public class SeedRequest
		{
			public int? MinZoom { get; set; }
			public int? MaxZoom { get; set; }
		}
	}
}

