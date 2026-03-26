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

		// GET: api/geoserver/layer/{layerId}
		[HttpGet("layer/{layerId}")]
		public async Task<ActionResult<GeoserverLayerResponseDto>> GetLayerDetail(long layerId)
		{
			var layer = await _geoserverService.GetLayerDetailAsync(layerId);
			if (layer == null)
				return NotFound();
			return Ok(layer);
		}

		[HttpGet("dxf-geojson/{layerId}")]
		public async Task<IActionResult> GetDxfGeoJson(long layerId, [FromQuery] bool convertToWgs84 = true)
		{
			var result = await _geoserverService.GetDxfLayerGeoJsonAsync(layerId, convertToWgs84);
			if (result == null)
			{
				return NotFound(new { message = $"Layer {layerId} not found or not published" });
			}

			return Ok(result);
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

