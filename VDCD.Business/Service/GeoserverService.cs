using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using ProjNet.CoordinateSystems;
using ProjNet.CoordinateSystems.Transformations;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using VDCD.Business.IService;
using VDCD.DataAccess;
using VDCD.Entities.DTO.Request;
using VDCD.Entities.Entities;

namespace VDCD.Business.Service
{
	public class GeoserverService : IGeoserverService
	{
		private readonly HttpClient _httpClient;
		private readonly AppDbContext _context;
		private readonly ILogger<GeoserverService> _logger;
		private readonly string _geoserverUrl;
		private readonly string _username;
		private readonly string _password;
		private readonly string _workspace = "ne";
		private readonly string _datastore = "postgre-vdcd-gis";

		private readonly IRepository<Layer> _layerRepository;
		private readonly IRepository<Feature> _featureRepository;
		private readonly IRepository<Project> _projectRepository;

		public GeoserverService(
			AppDbContext context,
			IConfiguration configuration,
			ILogger<GeoserverService> logger,
			IRepository<Feature> featureRepository,
			IRepository<Project> projectRepository,
			IRepository<Layer> layerRepository)
		{
			_context = context;
			_logger = logger;

			_geoserverUrl = configuration["Geoserver:Url"] ?? "http://localhost:8081/geoserver";
			_username = configuration["Geoserver:Username"] ?? "admin";
			_password = configuration["Geoserver:Password"] ?? "admin";
			_workspace = configuration["Geoserver:Workspace"] ?? "ne";
			_datastore = configuration["Geoserver:Datastore"] ?? "postgre-vdcd-gis";

			// Tạo HttpClient mới
			_httpClient = new HttpClient();
			_httpClient.Timeout = TimeSpan.FromMinutes(10);

			var authToken = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_username}:{_password}"));
			_httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", authToken);
			_httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

			_featureRepository = featureRepository;
			_projectRepository = projectRepository;
			_layerRepository = layerRepository;
		}
		public void Dispose()
		{
			_httpClient?.Dispose();
		}
		#region Connection Testing

		public async Task<bool> TestConnectionAsync()
		{
			try
			{
				var response = await _httpClient.GetAsync($"{_geoserverUrl}/rest/about/version.json");
				return response.IsSuccessStatusCode;
			}
			catch
			{
				return false;
			}
		}

		public async Task<string> DebugGeoServerConnectionAsync()
		{
			var sb = new StringBuilder();

			sb.AppendLine("===== GEO SERVER CONNECTION DEBUG =====");
			sb.AppendLine($"GeoServer URL: {_geoserverUrl}");
			sb.AppendLine($"Workspace: {_workspace}");
			sb.AppendLine($"Datastore: {_datastore}");
			sb.AppendLine("");

			// 1. Test connection
			sb.AppendLine("1. Testing basic connection...");
			var connected = await TestConnectionAsync();
			sb.AppendLine($"   Result: {(connected ? "✅ OK" : "❌ FAILED")}");

			if (!connected)
			{
				sb.AppendLine("   ⚠️ Không thể kết nối đến GeoServer. Kiểm tra:");
				sb.AppendLine("      - URL GeoServer có đúng không?");
				sb.AppendLine("      - GeoServer có đang chạy không?");
				sb.AppendLine("      - Username/password có đúng không?");
				return sb.ToString();
			}

			// 2. Check workspace
			sb.AppendLine("");
			sb.AppendLine("2. Checking workspace...");
			var wsExists = await CheckWorkspaceExistsAsync(_workspace);
			sb.AppendLine($"   Workspace '{_workspace}': {(wsExists ? "✅ EXISTS" : "❌ NOT FOUND")}");

			if (!wsExists)
			{
				sb.AppendLine("   ⚠️ Workspace không tồn tại. Đang tạo mới...");
				var created = await CreateWorkspaceAsync(_workspace);
				sb.AppendLine($"   Kết quả tạo workspace: {(created ? "✅ Thành công" : "❌ Thất bại")}");
			}

			// 3. Check datastore
			sb.AppendLine("");
			sb.AppendLine("3. Checking datastore...");
			var dsExists = await CheckDatastoreExistsAsync(_workspace, _datastore);
			sb.AppendLine($"   Datastore '{_datastore}': {(dsExists ? "✅ EXISTS" : "❌ NOT FOUND")}");

			if (!dsExists)
			{
				sb.AppendLine("   ⚠️ TROUBLESHOOT: Cần tạo datastore trong GeoServer UI:");
				sb.AppendLine($"      - URL: {_geoserverUrl}/web/?wicket:bookmarkablePage=:org.geoserver.web.data.store.StorePage");
				sb.AppendLine($"      - Workspace: {_workspace}");
				sb.AppendLine($"      - Data Source: PostGIS");
				sb.AppendLine($"      - Name: {_datastore}");
				sb.AppendLine($"      - Database: Tên database của bạn");
				sb.AppendLine($"      - Schema: public (hoặc schema chứa bảng features)");
				sb.AppendLine($"      - User/Password: Thông tin kết nối PostgreSQL");
			}

			// 4. List existing layers
			sb.AppendLine("");
			sb.AppendLine("4. Existing layers in GeoServer:");
			var layers = await GetGeoServerLayersAsync();
			if (layers.Any())
			{
				foreach (var layer in layers)
				{
					sb.AppendLine($"   - {layer}");
				}
			}
			else
			{
				sb.AppendLine("   Không có layer nào trong GeoServer");
			}

			return sb.ToString();
		}

		public async Task<List<string>> GetGeoServerLayersAsync()
		{
			try
			{
				var response = await _httpClient.GetAsync($"{_geoserverUrl}/rest/workspaces/{_workspace}/datastores/{_datastore}/featuretypes.json");
				if (!response.IsSuccessStatusCode) return new List<string>();

				var content = await response.Content.ReadAsStringAsync();
				var doc = JsonDocument.Parse(content);

				var layers = new List<string>();
				if (doc.RootElement.TryGetProperty("featureTypes", out var featureTypes))
				{
					if (featureTypes.TryGetProperty("featureType", out var featureType))
					{
						if (featureType.ValueKind == JsonValueKind.Array)
						{
							foreach (var item in featureType.EnumerateArray())
							{
								if (item.TryGetProperty("name", out var name))
								{
									layers.Add(name.GetString());
								}
							}
						}
						else if (featureType.TryGetProperty("name", out var singleName))
						{
							layers.Add(singleName.GetString());
						}
					}
				}

				return layers;
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "Error getting GeoServer layers");
				return new List<string>();
			}
		}

		#endregion

		#region Workspace & Datastore Management

		public async Task<bool> CreateWorkspaceAsync(string workspaceName)
		{
			try
			{
				var workspace = new { workspace = new { name = workspaceName } };
				var content = new StringContent(JsonSerializer.Serialize(workspace), Encoding.UTF8, "application/json");
				var response = await _httpClient.PostAsync($"{_geoserverUrl}/rest/workspaces", content);
				return response.IsSuccessStatusCode;
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "Error creating workspace");
				return false;
			}
		}

		public async Task<bool> CheckWorkspaceExistsAsync(string workspaceName)
		{
			try
			{
				var response = await _httpClient.GetAsync($"{_geoserverUrl}/rest/workspaces/{workspaceName}.json");
				return response.IsSuccessStatusCode;
			}
			catch
			{
				return false;
			}
		}

		public async Task<bool> CheckDatastoreExistsAsync(string workspaceName, string datastoreName)
		{
			try
			{
				var response = await _httpClient.GetAsync($"{_geoserverUrl}/rest/workspaces/{workspaceName}/datastores/{datastoreName}.json");
				return response.IsSuccessStatusCode;
			}
			catch
			{
				return false;
			}
		}

		public async Task<bool> EnsureWorkspaceAndDatastoreAsync()
		{
			// Kiểm tra workspace
			var workspaceExists = await CheckWorkspaceExistsAsync(_workspace);
			if (!workspaceExists)
			{
				_logger.LogWarning($"Workspace {_workspace} not found. Creating...");
				var created = await CreateWorkspaceAsync(_workspace);
				if (!created) return false;
			}

			// Kiểm tra datastore
			var datastoreExists = await CheckDatastoreExistsAsync(_workspace, _datastore);
			if (!datastoreExists)
			{
				_logger.LogError($"Datastore {_datastore} not found in workspace {_workspace}");
				_logger.LogInformation("Please create datastore manually in GeoServer UI first");
				return false;
			}

			return true;
		}

		#endregion

		#region Layer Management

		public async Task<bool> CheckLayerExistsAsync(string layerName)
		{
			try
			{
				var response = await _httpClient.GetAsync(
					$"{_geoserverUrl}/rest/workspaces/{_workspace}/datastores/{_datastore}/featuretypes/{layerName}.json");
				return response.IsSuccessStatusCode;
			}
			catch
			{
				return false;
			}
		}

		public async Task<bool> PublishLayerAsync(long layerId)
		{
			try
			{
				// Kiểm tra workspace và datastore trước
				var envReady = await EnsureWorkspaceAndDatastoreAsync();
				if (!envReady)
				{
					_logger.LogError("GeoServer environment not ready");
					return false;
				}

				var layer = _layerRepository.Get(false, x => x.Id == layerId);
				if (layer == null)
				{
					_logger.LogError($"Layer {layerId} not found in database");
					return false;
				}

				// Kiểm tra dữ liệu
				var features = _featureRepository.Gets(false, x => x.LayerId == layerId).ToList();
				if (!features.Any())
				{
					_logger.LogWarning($"Layer {layer.Name} has no features. Cannot publish empty layer.");
					return false;
				}

				// Xác định geometry type và SRID từ dữ liệu thực tế
				var sampleFeature = features.FirstOrDefault(f => f.Geom != null);
				string geomType = "Geometry";
				int srid = 4326;

				if (sampleFeature?.Geom != null)
				{
					geomType = sampleFeature.Geom.GeometryType; // Ví dụ: "MultiPolygon", "Point", v.v.
					srid = sampleFeature.Geom.SRID == 0 ? 4326 : sampleFeature.Geom.SRID;
				}

				var geoserverLayerName = layer.Name ?? $"layer_{layerId}";

				// Tính bounds từ dữ liệu
				var bounds = await GetLayerBoundsAsync(layerId);

				var sql = $@"
                    SELECT 
                        f.id,
                        f.properties::text as properties,
                        f.geom::geometry as geom
                    FROM features f
                    WHERE f.layer_id = {layerId}";

				var featureType = new
				{
					featureType = new
					{
						name = geoserverLayerName,
						nativeName = "features",
						title = layer.Name,
						@abstract = layer.Description ?? "",
						srs = $"EPSG:{srid}",
						nativeBoundingBox = new
						{
							minx = bounds[0],
							miny = bounds[1],
							maxx = bounds[2],
							maxy = bounds[3],
							crs = $"EPSG:{srid}"
						},
						latLonBoundingBox = new
						{
							minx = bounds[0],
							miny = bounds[1],
							maxx = bounds[2],
							maxy = bounds[3],
							crs = "EPSG:4326"
						},
						enabled = true,
						metadata = new
						{
							entry = new[]
							{
								new
								{
									key = "JDBC_VIRTUAL_TABLE",
									virtualTable = new
									{
										name = geoserverLayerName,
										sql = sql,
										escapeSql = false,
										geometry = new
										{
											name = "geom",
											type = geomType,
											srid = srid
										},
										parameters = new object[0]
									}
								}
							}
						}
					}
				};

				// Log request để debug
				var jsonRequest = JsonSerializer.Serialize(featureType, new JsonSerializerOptions { WriteIndented = true });
				_logger.LogInformation($"Publishing layer with config: {jsonRequest}");

				var content = new StringContent(JsonSerializer.Serialize(featureType), Encoding.UTF8, "application/json");

				// Nếu layer đã tồn tại, cần PUT thay vì POST
				var layerExists = await CheckLayerExistsAsync(geoserverLayerName);
				HttpResponseMessage response;

				if (layerExists)
				{
					_logger.LogInformation($"Layer {geoserverLayerName} already exists. Updating...");
					response = await _httpClient.PutAsync(
						$"{_geoserverUrl}/rest/workspaces/{_workspace}/datastores/{_datastore}/featuretypes/{geoserverLayerName}",
						content);
				}
				else
				{
					_logger.LogInformation($"Creating new layer {geoserverLayerName}...");
					response = await _httpClient.PostAsync(
						$"{_geoserverUrl}/rest/workspaces/{_workspace}/datastores/{_datastore}/featuretypes",
						content);
				}

				if (response.IsSuccessStatusCode)
				{
					// Refresh layer cache trong GeoServer
					await ReloadLayerAsync(geoserverLayerName);

					// Gán style phù hợp
					await EnsureStyleExistsAsync(GetStyleNameForGeometry(geomType), geoserverLayerName, geomType);

					_logger.LogInformation($"Layer {geoserverLayerName} published/updated successfully");
					return true;
				}

				var errorBody = await response.Content.ReadAsStringAsync();
				_logger.LogError($"Publish failed: {response.StatusCode} - {errorBody}");
				return false;
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, $"Error publishing layer {layerId}");
				return false;
			}
		}

		public async Task<bool> UnpublishLayerAsync(long layerId)
		{
			try
			{
				var layer = _layerRepository.Get(false, x => x.Id == layerId);
				if (layer == null || string.IsNullOrEmpty(layer.Name))
					return false;

				var response = await _httpClient.DeleteAsync(
					$"{_geoserverUrl}/rest/workspaces/{_workspace}/datastores/{_datastore}/featuretypes/{layer.Name}");

				if (response.IsSuccessStatusCode)
				{
					await _context.SaveChangesAsync();
					_logger.LogInformation($"Layer {layer.Name} unpublished successfully");
					return true;
				}

				return false;
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, $"Error unpublishing layer {layerId}");
				return false;
			}
		}

		private async Task ReloadLayerAsync(string layerName)
		{
			try
			{
				// Reload layer cache
				var response = await _httpClient.PostAsync(
					$"{_geoserverUrl}/rest/workspaces/{_workspace}/datastores/{_datastore}/featuretypes/{layerName}/reload",
					null);

				if (response.IsSuccessStatusCode)
					_logger.LogInformation($"Layer {layerName} reloaded");
			}
			catch (Exception ex)
			{
				_logger.LogWarning($"Could not reload layer: {ex.Message}");
			}
		}

		#endregion

		#region Style Management

		private string GetStyleNameForGeometry(string geomType)
		{
			geomType = geomType.ToLower();
			if (geomType.Contains("point")) return "point_style";
			if (geomType.Contains("line")) return "line_style";
			if (geomType.Contains("polygon")) return "polygon_style";
			return "raster_style";
		}

		private async Task<bool> EnsureStyleExistsAsync(string styleName, string layerName, string geomType)
		{
			try
			{
				// Kiểm tra style đã tồn tại chưa
				var response = await _httpClient.GetAsync($"{_geoserverUrl}/rest/styles/{styleName}.json");

				if (!response.IsSuccessStatusCode)
				{
					// Tạo style phù hợp với geometry type
					string sldContent = GetDefaultStyleForGeometry(geomType);

					var content = new StringContent(sldContent, Encoding.UTF8, "application/vnd.ogc.sld+xml");
					var createResponse = await _httpClient.PostAsync(
						$"{_geoserverUrl}/rest/styles?name={styleName}",
						content);

					if (!createResponse.IsSuccessStatusCode)
					{
						var error = await createResponse.Content.ReadAsStringAsync();
						_logger.LogWarning($"Could not create style {styleName}: {error}");
						return false;
					}

					_logger.LogInformation($"Created style {styleName}");
				}

				// Gán style cho layer
				var payload = new
				{
					layer = new
					{
						defaultStyle = new { name = styleName }
					}
				};

				var jsonContent = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
				var assignResponse = await _httpClient.PutAsync(
					$"{_geoserverUrl}/rest/layers/{_workspace}:{layerName}",
					jsonContent);

				if (assignResponse.IsSuccessStatusCode)
				{
					_logger.LogInformation($"Assigned style {styleName} to layer {layerName}");
				}

				return assignResponse.IsSuccessStatusCode;
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "Error ensuring style");
				return false;
			}
		}

		private string GetDefaultStyleForGeometry(string geomType)
		{
			geomType = geomType.ToLower();

			if (geomType.Contains("point"))
			{
				return @"<?xml version=""1.0"" encoding=""UTF-8""?>
<StyledLayerDescriptor version=""1.0.0"">
  <NamedLayer>
    <Name>point_style</Name>
    <UserStyle>
      <Title>Point Style</Title>
      <FeatureTypeStyle>
        <Rule>
          <PointSymbolizer>
            <Graphic>
              <Mark>
                <WellKnownName>circle</WellKnownName>
                <Fill>
                  <CssParameter name=""fill"">#FF0000</CssParameter>
                </Fill>
              </Mark>
              <Size>6</Size>
            </Graphic>
          </PointSymbolizer>
        </Rule>
      </FeatureTypeStyle>
    </UserStyle>
  </NamedLayer>
</StyledLayerDescriptor>";
			}
			else if (geomType.Contains("line"))
			{
				return @"<?xml version=""1.0"" encoding=""UTF-8""?>
<StyledLayerDescriptor version=""1.0.0"">
  <NamedLayer>
    <Name>line_style</Name>
    <UserStyle>
      <Title>Line Style</Title>
      <FeatureTypeStyle>
        <Rule>
          <LineSymbolizer>
            <Stroke>
              <CssParameter name=""stroke"">#0000FF</CssParameter>
              <CssParameter name=""stroke-width"">2</CssParameter>
            </Stroke>
          </LineSymbolizer>
        </Rule>
      </FeatureTypeStyle>
    </UserStyle>
  </NamedLayer>
</StyledLayerDescriptor>";
			}
			else if (geomType.Contains("polygon"))
			{
				return @"<?xml version=""1.0"" encoding=""UTF-8""?>
<StyledLayerDescriptor version=""1.0.0"">
  <NamedLayer>
    <Name>polygon_style</Name>
    <UserStyle>
      <Title>Polygon Style</Title>
      <FeatureTypeStyle>
        <Rule>
          <PolygonSymbolizer>
            <Fill>
              <CssParameter name=""fill"">#888888</CssParameter>
              <CssParameter name=""fill-opacity"">0.5</CssParameter>
            </Fill>
            <Stroke>
              <CssParameter name=""stroke"">#000000</CssParameter>
              <CssParameter name=""stroke-width"">1</CssParameter>
            </Stroke>
          </PolygonSymbolizer>
        </Rule>
      </FeatureTypeStyle>
    </UserStyle>
  </NamedLayer>
</StyledLayerDescriptor>";
			}
			else // raster
			{
				return @"<?xml version=""1.0"" encoding=""UTF-8""?>
<StyledLayerDescriptor version=""1.0.0"">
  <NamedLayer>
    <Name>raster_style</Name>
    <UserStyle>
      <Title>Raster Style</Title>
      <FeatureTypeStyle>
        <Rule>
          <RasterSymbolizer>
            <Opacity>1.0</Opacity>
          </RasterSymbolizer>
        </Rule>
      </FeatureTypeStyle>
    </UserStyle>
  </NamedLayer>
</StyledLayerDescriptor>";
			}
		}

		#endregion

		#region Layer Information

		public async Task<TileInfoDto> GetTileInfoAsync(long layerId)
		{
			try
			{
				var layer = _layerRepository.Get(false, x => x.Id == layerId);
				if (layer == null) return null;

				// Kiểm tra layer có tồn tại trong GeoServer không
				var layerExists = await CheckLayerExistsAsync(layer.Name);
				if (!layerExists)
				{
					_logger.LogWarning($"Layer {layer.Name} not found in GeoServer");
					return null;
				}

				var bounds = await GetLayerBoundsAsync(layerId);
				var isRaster = layer.LayerType?.ToUpper() == "RASTER";

				return new TileInfoDto
				{
					LayerId = layer.Id,
					LayerName = layer.Name,
					Workspace = _workspace,
					GeoserverLayer = layer.Name,
					WmsUrl = $"{_geoserverUrl.TrimEnd('/')}/{_workspace}/wms?service=WMS&version=1.1.1&request=GetMap&layers={_workspace}:{layer.Name}&format=image/png&transparent=true",
					WfsUrl = $"{_geoserverUrl.TrimEnd('/')}/{_workspace}/ows?service=WFS&version=2.0.0&request=GetFeature&typeName={_workspace}:{layer.Name}&outputFormat=application/json",
					TileUrl = $"{_geoserverUrl.TrimEnd('/')}/gwc/service/wmts?layer={_workspace}:{layer.Name}&tilematrixset=EPSG:900913&Service=WMTS&Request=GetTile&Version=1.0.0&Format=image/png&TileMatrix=EPSG:900913:{{z}}&TileCol={{x}}&TileRow={{y}}",
					Bounds = bounds,
					MinZoom = 0,
					MaxZoom = 22
				};
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, $"Error getting tile info for layer {layerId}");
				return null;
			}
		}

		public async Task<GeoserverLayerResponseDto> GetLayerDetailAsync1(long layerId)
		{
			try
			{
				var layer = _layerRepository.Get(false, x => x.Id == layerId);
				if (layer == null) return null;

				var bounds = await GetLayerBoundsAsync(layerId);
				var center = new double[] { (bounds[0] + bounds[2]) / 2, (bounds[1] + bounds[3]) / 2 };
				var featureCount = _featureRepository.Gets(false, x => x.LayerId == layerId).Count();

				var isRaster = layer.LayerType?.ToUpper() == "RASTER";
				var geomType = "Polygon";

				var sampleFeature = _featureRepository.Gets(false, x => x.LayerId == layerId && x.Geom != null).FirstOrDefault();
				if (sampleFeature?.Geom != null)
				{
					geomType = sampleFeature.Geom.GeometryType;
				}
				await DebugGeoServerConnectionAsync();
				return new GeoserverLayerResponseDto
				{
					Id = layer.Id.ToString(),
					ResourceTypeCode = isRaster ? "TRUC_GIAO" : (layer.LayerType?.ToUpper() == "POINTCLOUD" ? "PC" : "VECTOR"),
					ResourceTypeName = isRaster ? "Ảnh trực giao" : $"Lớp {geomType}",
					Size = (featureCount * 1024).ToString(),
					Status = "FINISHED",
					CreatedAt = DateTime.UtcNow,
					CreatedBy = "system",
					UpdatedAt = DateTime.UtcNow,
					UpdatedBy = "system",
					Bounds = bounds,
					Center = center,
					MinZoom = 0,
					MaxZoom = 22,
					FileName = isRaster ? $"{layer.Name}.tif" : $"{layer.Name}.geojson",
					Description = layer.Description ?? $"Layer {layer.Name} ({geomType})",
					Url = $"{_geoserverUrl.TrimEnd('/')}/{_workspace}/wms?service=WMS&version=1.1.1&layers={_workspace}:{layer.Name}&format=image/png&transparent=true",
					PathSegment = $"/geoserver/{_workspace}/wms?service=WMS&version=1.1.1&layers={_workspace}:{layer.Name}&format=image/png&transparent=true&bbox={{bbox-epsg-3857}}&width=256&height=256&srs=EPSG:3857",
					Proj4 = layer.Srs switch
					{
						"EPSG:4326" => "+proj=longlat +datum=WGS84 +no_defs",
						"EPSG:3857" => "+proj=merc +a=6378137 +b=6378137 +lat_ts=0 +lon_0=0 +x_0=0 +y_0=0 +k=1 +units=m +nadgrids=@null +wktext +no_defs",
						"EPSG:3405" => "+proj=tmerc +lat_0=0 +lon_0=105 +k=0.9999 +x_0=500000 +y_0=0 +ellps=WGS84 +units=m +no_defs",
						_ => "+proj=longlat +datum=WGS84 +no_defs"
					}
				};
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, $"Error getting layer detail for {layerId}");
				return null;
			}
		}
		public async Task<GeoserverLayerResponseDto> GetLayerDetailAsync2(long layerId)
		{
			try
			{
				var layer = _layerRepository.Get(false, x => x.Id == layerId);
				if (layer == null) return null;

				var isRaster = layer.LayerType?.ToUpper() == "RASTER";

				// 🔥 QUAN TRỌNG: lấy đúng tên layer trên GeoServer
				var safeLayerName = Regex.Replace(layer.Name, @"[^a-zA-Z0-9_]", "_");
				var geoLayerName = isRaster
					? $"store_{safeLayerName}_{layer.Id}"
					: layer.Name;

				// ======================
				// Bounds (fallback nếu raster không có feature)
				// ======================
				double[] bounds;

				try
				{
					bounds = await GetLayerBoundsAsync(layerId);
				}
				catch
				{
					// fallback cho raster
					bounds = new double[] { 0, 0, 0, 0 };
				}

				var center = new double[]
				{
			(bounds[0] + bounds[2]) / 2,
			(bounds[1] + bounds[3]) / 2
				};

				var featureCount = isRaster
					? 1
					: _featureRepository.Gets(false, x => x.LayerId == layerId).Count();

				var geomType = "Raster";

				if (!isRaster)
				{
					var sampleFeature = _featureRepository
						.Gets(false, x => x.LayerId == layerId && x.Geom != null)
						.FirstOrDefault();

					if (sampleFeature?.Geom != null)
					{
						geomType = sampleFeature.Geom.GeometryType;
					}
				}

				// ======================
				// URL chuẩn GeoServer
				// ======================
				var baseUrl = _geoserverUrl.TrimEnd('/');

				var wmsUrl =
					$"{baseUrl}/{_workspace}/wms?" +
					$"service=WMS&version=1.1.1&request=GetMap" +
					$"&layers={_workspace}:{geoLayerName}" +
					$"&format=image/png&transparent=true";

				var tileUrl =
					$"/geoserver/{_workspace}/wms?" +
					$"service=WMS&version=1.1.1&request=GetMap" +
					$"&layers={_workspace}:{geoLayerName}" +
					$"&format=image/png&transparent=true" +
					$"&bbox={{bbox-epsg-3857}}&width=256&height=256&srs=EPSG:3857";

				return new GeoserverLayerResponseDto
				{
					Id = layer.Id.ToString(),

					ResourceTypeCode = isRaster ? "TRUC_GIAO" :
						(layer.LayerType?.ToUpper() == "POINTCLOUD" ? "PC" : "VECTOR"),

					ResourceTypeName = isRaster
						? "Ảnh trực giao"
						: $"Lớp {geomType}",

					Size = (featureCount * 1024).ToString(),
					Status = "FINISHED",

					CreatedAt = DateTime.UtcNow,
					CreatedBy = "system",
					UpdatedAt = DateTime.UtcNow,
					UpdatedBy = "system",

					Bounds = bounds,
					Center = center,

					MinZoom = 0,
					MaxZoom = 22,

					FileName = isRaster
						? $"{geoLayerName}.tif"
						: $"{layer.Name}.geojson",

					Description = layer.Description ?? $"Layer {layer.Name}",

					Url = wmsUrl,
					PathSegment = tileUrl,

					Proj4 = layer.Srs switch
					{
						"EPSG:4326" => "+proj=longlat +datum=WGS84 +no_defs",
						"EPSG:3857" => "+proj=merc +a=6378137 +b=6378137 +lat_ts=0 +lon_0=0 +x_0=0 +y_0=0 +k=1 +units=m +nadgrids=@null +wktext +no_defs",
						_ => "+proj=longlat +datum=WGS84 +no_defs"
					}
				};
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, $"❌ Error getting layer detail for {layerId}");
				return null;
			}
		}

		public async Task<List<GeoserverLayerResponseDto>> GetPublishedLayersAsync()
		{
			try
			{
				var publishedLayers = _layerRepository.Gets(false).ToList();
				var result = new List<GeoserverLayerResponseDto>();

				foreach (var layer in publishedLayers)
				{
					var detail = await GetLayerDetailAsync(layer.Id);
					if (detail != null)
					{
						result.Add(detail);
					}
				}

				return result;
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "Error getting published layers");
				return new List<GeoserverLayerResponseDto>();
			}
		}

		#endregion

		#region Debug Methods

		public async Task<string> DebugLayerDataAsync(long layerId)
		{
			try
			{
				var layer = _layerRepository.Get(false, x => x.Id == layerId);
				if (layer == null) return "Layer not found";

				var sb = new StringBuilder();
				sb.AppendLine($"===== LAYER DEBUG: {layer.Name} (ID: {layerId}) =====");

				// Đếm số features
				var features = _featureRepository.Gets(false, x => x.LayerId == layerId).ToList();
				sb.AppendLine($"1. Features in database: {features.Count}");

				if (features.Count == 0)
				{
					sb.AppendLine("   ⚠️ KHÔNG CÓ DỮ LIỆU! Layer sẽ hiển thị trống.");
					return sb.ToString();
				}

				// Kiểm tra features có geometry không
				var featuresWithGeom = features.Count(f => f.Geom != null);
				sb.AppendLine($"2. Features with geometry: {featuresWithGeom}/{features.Count}");

				if (featuresWithGeom == 0)
				{
					sb.AppendLine("   ⚠️ KHÔNG CÓ GEOMETRY! Dữ liệu không có hình học.");
					return sb.ToString();
				}

				// Lấy mẫu 1 feature để kiểm tra geometry
				var sampleFeature = features.FirstOrDefault(f => f.Geom != null);
				if (sampleFeature != null)
				{
					sb.AppendLine($"3. Sample feature:");
					sb.AppendLine($"   - ID: {sampleFeature.Id}");
					sb.AppendLine($"   - Geometry type: {sampleFeature.Geom?.GeometryType}");
					sb.AppendLine($"   - Is valid: {sampleFeature.Geom?.IsValid}");
					sb.AppendLine($"   - Is empty: {sampleFeature.Geom?.IsEmpty}");
					sb.AppendLine($"   - SRID: {sampleFeature.Geom?.SRID}");

					// Lấy bounds của geometry
					var env = sampleFeature.Geom?.Envelope;
					if (env != null)
					{
						sb.AppendLine($"   - Bounds: X({env.EnvelopeInternal.MinX:F6} - {env.EnvelopeInternal.MaxX:F6}), Y({env.EnvelopeInternal.MinY:F6} - {env.EnvelopeInternal.MaxY:F6})");
					}
				}

				// Tính tổng bounds
				var bounds = await GetLayerBoundsAsync(layerId);
				sb.AppendLine($"4. Layer bounds: [{bounds[0]:F6}, {bounds[1]:F6}, {bounds[2]:F6}, {bounds[3]:F6}]");

				// Kiểm tra trong GeoServer
				sb.AppendLine($"5. GeoServer status:");
				var layerExists = await CheckLayerExistsAsync(layer.Name);
				sb.AppendLine($"   - Layer exists: {(layerExists ? "✅" : "❌")}");

				if (layerExists)
				{
					var geoserverLayers = await GetGeoServerLayersAsync();
					sb.AppendLine($"   - Layers in GeoServer: {string.Join(", ", geoserverLayers)}");
				}

				return sb.ToString();
			}
			catch (Exception ex)
			{
				return $"Error: {ex.Message}";
			}
		}

		public async Task<string> TestLayerDisplayAsync(long layerId)
		{
			try
			{
				var layer = _layerRepository.Get(false, x => x.Id == layerId);
				if (layer == null) return "Layer not found";

				var sb = new StringBuilder();
				sb.AppendLine($"===== TEST LAYER DISPLAY: {layer.Name} =====");

				// 1. Kiểm tra dữ liệu
				var featureCount = _featureRepository.Gets(false, x => x.LayerId == layerId).Count();
				sb.AppendLine($"1. Features in database: {featureCount}");

				// 2. Kiểm tra layer trong GeoServer
				var layerExists = await CheckLayerExistsAsync(layer.Name);
				sb.AppendLine($"2. Layer exists in GeoServer: {(layerExists ? "✅" : "❌")}");

				if (!layerExists)
				{
					sb.AppendLine("   ❌ Layer chưa được publish. Cần chạy PublishLayerAsync trước.");
					return sb.ToString();
				}

				// 3. Lấy bounds
				var bounds = await GetLayerBoundsAsync(layerId);
				sb.AppendLine($"3. Layer bounds: [{bounds[0]:F6}, {bounds[1]:F6}, {bounds[2]:F6}, {bounds[3]:F6}]");

				// 4. Tạo URL test trực tiếp
				var wmsUrl = $"{_geoserverUrl.TrimEnd('/')}/{_workspace}/wms?service=WMS&version=1.1.1&request=GetMap&layers={_workspace}:{layer.Name}&bbox={bounds[0]},{bounds[1]},{bounds[2]},{bounds[3]}&width=512&height=512&srs=EPSG:4326&format=image/png&transparent=true";

				sb.AppendLine($"4. Test WMS URL (click để kiểm tra):");
				sb.AppendLine($"   {wmsUrl}");

				// 5. Thử GetFeature request
				var wfsUrl = $"{_geoserverUrl.TrimEnd('/')}/{_workspace}/ows?service=WFS&version=2.0.0&request=GetFeature&typeName={_workspace}:{layer.Name}&outputFormat=application/json&count=1";
				sb.AppendLine($"5. Test WFS URL:");
				sb.AppendLine($"   {wfsUrl}");

				// 6. Kiểm tra style
				sb.AppendLine($"6. Style info:");
				sb.AppendLine($"   - Layer type: {layer.LayerType ?? "Unknown"}");

				return sb.ToString();
			}
			catch (Exception ex)
			{
				return $"Error: {ex.Message}";
			}
		}

		#endregion

		#region Helper Methods

		private async Task<double[]> GetLayerBoundsAsync1(long layerId)
		{
			try
			{
				var features = _featureRepository.Gets(false, x => x.LayerId == layerId).ToList();

				if (!features.Any() || features.All(f => f.Geom == null))
					return new double[] { 105.0, 18.0, 106.0, 20.0 };

				double minX = double.MaxValue;
				double minY = double.MaxValue;
				double maxX = double.MinValue;
				double maxY = double.MinValue;
				bool hasValidGeom = false;

				foreach (var feature in features)
				{
					if (feature.Geom == null) continue;

					var env = feature.Geom.Envelope;
					if (env == null) continue;

					minX = Math.Min(minX, env.EnvelopeInternal.MinX);
					minY = Math.Min(minY, env.EnvelopeInternal.MinY);
					maxX = Math.Max(maxX, env.EnvelopeInternal.MaxX);
					maxY = Math.Max(maxY, env.EnvelopeInternal.MaxY);
					hasValidGeom = true;
				}

				if (!hasValidGeom)
					return new double[] { 105.0, 18.0, 106.0, 20.0 };

				// Thêm một chút padding (10%)
				double width = maxX - minX;
				double height = maxY - minY;
				double paddingX = width * 0.1;
				double paddingY = height * 0.1;

				// Đảm bảo padding tối thiểu
				paddingX = Math.Max(paddingX, 0.01);
				paddingY = Math.Max(paddingY, 0.01);

				return new double[]
				{
					minX - paddingX,
					minY - paddingY,
					maxX + paddingX,
					maxY + paddingY
				};
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "Error calculating bounds");
				return new double[] { 105.0, 18.0, 106.0, 20.0 };
			}
		}
		private async Task<double[]> GetLayerBoundsAsync(long layerId)
		{
			try
			{
				var features = _featureRepository.Gets(false, x => x.LayerId == layerId).ToList();

				if (!features.Any() || features.All(f => f.Geom == null))
				{
					// Fallback bounds cho VN-2000 (khu vực Hà Nội)
					return new double[] { 450000, 2000000, 650000, 2300000 };
				}

				double minX = double.MaxValue;
				double minY = double.MaxValue;
				double maxX = double.MinValue;
				double maxY = double.MinValue;
				bool hasValidGeom = false;

				foreach (var feature in features)
				{
					if (feature.Geom == null) continue;

					var env = feature.Geom.Envelope;
					if (env == null) continue;

					minX = Math.Min(minX, env.EnvelopeInternal.MinX);
					minY = Math.Min(minY, env.EnvelopeInternal.MinY);
					maxX = Math.Max(maxX, env.EnvelopeInternal.MaxX);
					maxY = Math.Max(maxY, env.EnvelopeInternal.MaxY);
					hasValidGeom = true;
				}

				if (!hasValidGeom)
				{
					return new double[] { 450000, 2000000, 650000, 2300000 };
				}

				// Thêm padding 5% (cho VN-2000, padding nhỏ hơn)
				double width = maxX - minX;
				double height = maxY - minY;
				double paddingX = width * 0.05;
				double paddingY = height * 0.05;

				paddingX = Math.Max(paddingX, 1000); // Tối thiểu 1000 mét
				paddingY = Math.Max(paddingY, 1000);

				return new double[]
				{
			minX - paddingX,
			minY - paddingY,
			maxX + paddingX,
			maxY + paddingY
				};
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "Error calculating bounds");
				return new double[] { 450000, 2000000, 650000, 2300000 };
			}
		}

		#endregion
		// Thêm vào GeoserverService
		public async Task<bool> PublishDirectRasterAsync(Layer layer)
		{
			try
			{
				if (string.IsNullOrEmpty(layer.FilePath) || !System.IO.File.Exists(layer.FilePath))
				{
					_logger.LogError($"File not found: {layer.FilePath}");
					return false;
				}

				var workspace = _workspace;
				var safeLayerName = Regex.Replace(layer.Name, @"[^a-zA-Z0-9_]", "_");
				var coverageStoreName = $"store_{safeLayerName}_{layer.Id}";

				// ======================
				// 🔥 1. Upload GeoTIFF trực tiếp (QUAN TRỌNG NHẤT)
				// ======================
				var uploadUrl =
					$"{_geoserverUrl}/rest/workspaces/{workspace}/coveragestores/{coverageStoreName}/file.geotiff";

				using var fs = System.IO.File.OpenRead(layer.FilePath);
				var content = new StreamContent(fs);
				content.Headers.ContentType = new MediaTypeHeaderValue("image/tiff");

				var response = await _httpClient.PutAsync(uploadUrl, content);

				if (!response.IsSuccessStatusCode)
				{
					var error = await response.Content.ReadAsStringAsync();
					_logger.LogError($"❌ Upload GeoTIFF failed: {error}");
					return false;
				}

				// ======================
				// 2. Tạo style RGB
				// ======================
				await CreateRGBStyleAsync();

				// ======================
				// 3. Update layer (set style)
				// ======================
				var layerConfig = new
				{
					layer = new
					{
						defaultStyle = new { name = "raster_rgb_style" }
					}
				};

				var json = JsonSerializer.Serialize(layerConfig);
				var layerContent = new StringContent(json, Encoding.UTF8, "application/json");

				await _httpClient.PutAsync(
					$"{_geoserverUrl}/rest/layers/{workspace}:{safeLayerName}",
					layerContent
				);
/*				var metadata = new Dictionary<string, object>
				{
					["geoLayerName"] = coverageStoreName
				};

				layer.Metadata = JsonSerializer.Serialize(metadata);
				_layerRepository.Update(layer);
				_context.SaveChanges();*/
				_logger.LogInformation($"✅ Raster published: {layer.Name}");

				return true;
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "❌ Error publishing raster");
				return false;
			}
		}

		/*public async Task<bool> PublishVectorLayerAsync(long layerId)
		{
			try
			{
				var layer = _layerRepository.Get(false, x => x.Id == layerId);
				if (layer == null) return false;

				var envReady = await EnsureWorkspaceAndDatastoreAsync();
				if (!envReady) return false;

				var features = _featureRepository.Gets(false, x => x.LayerId == layerId).ToList();
				if (!features.Any()) return false;

				var sampleFeature = features.FirstOrDefault(f => f.Geom != null);
				string geomType = sampleFeature?.Geom?.GeometryType ?? "Geometry";
				int srid = sampleFeature?.Geom?.SRID == 0 ? 4326 : (sampleFeature?.Geom?.SRID ?? 4326);

				var bounds = await GetLayerBoundsAsync(layerId);

				var sql = $@"
            SELECT 
                f.id,
                f.properties::text as properties,
                f.geom::geometry as geom
            FROM features f
            WHERE f.layer_id = {layerId}";

				var featureType = new
				{
					featureType = new
					{
						name = layer.Name,
						nativeName = "features",
						title = layer.Name,
						@abstract = layer.Description ?? "",
						srs = $"EPSG:{srid}",
						nativeBoundingBox = new
						{
							minx = bounds[0],
							miny = bounds[1],
							maxx = bounds[2],
							maxy = bounds[3],
							crs = $"EPSG:{srid}"
						},
						latLonBoundingBox = new
						{
							minx = bounds[0],
							miny = bounds[1],
							maxx = bounds[2],
							maxy = bounds[3],
							crs = "EPSG:4326"
						},
						enabled = true,
						metadata = new
						{
							entry = new[]
							{
						new
						{
							key = "JDBC_VIRTUAL_TABLE",
							virtualTable = new
							{
								name = layer.Name,
								sql = sql,
								escapeSql = false,
								geometry = new
								{
									name = "geom",
									type = geomType,
									srid = srid
								},
								parameters = new object[0]
							}
						}
					}
						}
					}
				};

				var content = new StringContent(
					JsonSerializer.Serialize(featureType),
					Encoding.UTF8,
					"application/json");

				var layerExists = await CheckLayerExistsAsync(layer.Name);
				HttpResponseMessage response;

				if (layerExists)
				{
					response = await _httpClient.PutAsync(
						$"{_geoserverUrl}/rest/workspaces/{_workspace}/datastores/{_datastore}/featuretypes/{layer.Name}",
						content);
				}
				else
				{
					response = await _httpClient.PostAsync(
						$"{_geoserverUrl}/rest/workspaces/{_workspace}/datastores/{_datastore}/featuretypes",
						content);
				}

				if (response.IsSuccessStatusCode)
				{
					await CreateDynamicStyleForVector(layerId);
					_logger.LogInformation($"Vector layer {layer.Name} published");
					return true;
				}

				var error = await response.Content.ReadAsStringAsync();
				_logger.LogError($"Failed: {error}");
				return false;
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "Error publishing vector");
				return false;
			}
		}*/

		private async Task CreateRGBStyleAsync()
		{
			var styleName = "raster_rgb_style";

			var response = await _httpClient.GetAsync($"{_geoserverUrl}/rest/styles/{styleName}.json");
			if (response.IsSuccessStatusCode) return;

			var sldContent = @"<?xml version=""1.0"" encoding=""UTF-8""?>
<StyledLayerDescriptor version=""1.0.0"">
  <NamedLayer>
    <Name>raster_rgb_style</Name>
    <UserStyle>
      <Title>RGB Raster Style</Title>
      <FeatureTypeStyle>
        <Rule>
          <RasterSymbolizer>
            <Opacity>1.0</Opacity>
            <ChannelSelection>
              <RedChannel><SourceChannelName>1</SourceChannelName></RedChannel>
              <GreenChannel><SourceChannelName>2</SourceChannelName></GreenChannel>
              <BlueChannel><SourceChannelName>3</SourceChannelName></BlueChannel>
            </ChannelSelection>
          </RasterSymbolizer>
        </Rule>
      </FeatureTypeStyle>
    </UserStyle>
  </NamedLayer>
</StyledLayerDescriptor>";

			var content = new StringContent(sldContent, Encoding.UTF8, "application/vnd.ogc.sld+xml");
			await _httpClient.PostAsync($"{_geoserverUrl}/rest/styles?name={styleName}", content);
		}
		// Thêm các method này vào cuối class GeoserverService, trước dấu ngoặc đóng cuối cùng

		#region GeoWebCache Management

		/// <summary>
		/// Bật GeoWebCache cho layer raster vừa publish
		/// </summary>
		public async Task<bool> EnableGeoWebCacheAsync(string workspace, string layerName)
		{
			try
			{
				var realBounds = await GetLayerBoundsAsync(_workspace, layerName);
				var fullLayerName = $"{workspace}:{layerName}";

				// 🔥 Tạo XML với bounds động từ tham số
				var xmlContent = $@"<?xml version=""1.0"" encoding=""UTF-8""?>
<GeoServerLayer>
    <name>{fullLayerName}</name>
    <enabled>true</enabled>
    <gridSubsets>
        <gridSubset>
            <gridSetName>EPSG:4326</gridSetName>
            <extent>
                <coords>
                    <double>{realBounds[0]}</double>
                    <double>{realBounds[1]}</double>
                    <double>{realBounds[2]}</double>
                    <double>{realBounds[3]}</double>
                </coords>
            </extent>
        </gridSubset>
        <gridSubset>
            <gridSetName>EPSG:900913</gridSetName>
        </gridSubset>
    </gridSubsets>
    <metaWidthHeight>
        <int>4</int>
        <int>4</int>
    </metaWidthHeight>
    <formats>
        <string>image/png</string>
    </formats>
    <gutter>0</gutter>
</GeoServerLayer>";

				var content = new StringContent(xmlContent, Encoding.UTF8, "application/xml");
				var response = await _httpClient.PutAsync(
					$"{_geoserverUrl}/gwc/rest/layers/{fullLayerName}.xml",
					content
				);

				if (response.IsSuccessStatusCode)
				{
				//	_logger.LogInformation($"✅ Added {fullLayerName} to GWC with bounds: {bounds.MinX},{bounds.MinY},{bounds.MaxX},{bounds.MaxY}");
					return true;
				}

				var error = await response.Content.ReadAsStringAsync();
				_logger.LogError($"❌ Failed: {error}");
				return false;
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "Error enabling GWC");
				return false;
			}
		}
		public async Task<bool> EnableGeoWebCacheAsync1(string workspace, string layerName)
		{
			try
			{
				var fullLayerName = $"{workspace}:{layerName}";

				// Kiểm tra layer đã tồn tại trong GWC chưa
				var checkUrl = $"{_geoserverUrl}/gwc/rest/layers/{fullLayerName}.json";
				var checkResponse = await _httpClient.GetAsync(checkUrl);

				// 🔥 DÙNG XML VỚI CẤU HÌNH ĐẦY ĐỦ GRID SUBSETS
				var xmlContent = $@"<?xml version=""1.0"" encoding=""UTF-8""?>
<GeoServerLayer>
    <name>{fullLayerName}</name>
    <enabled>true</enabled>
    <gridSubsets>
        <gridSubset>
            <gridSetName>EPSG:900913</gridSetName>
        </gridSubset>
        <gridSubset>
            <gridSetName>EPSG:4326</gridSetName>
        </gridSubset>
    </gridSubsets>
    <metaWidthHeight>
        <int>4</int>
        <int>4</int>
    </metaWidthHeight>
    <formats>
        <string>image/png</string>
        <string>image/png8</string>
    </formats>
    <gutter>0</gutter>
</GeoServerLayer>";

				var content = new StringContent(xmlContent, Encoding.UTF8, "application/xml");

				// 🔥 DÙNG PUT ĐỂ TẠO HOẶC CẬP NHẬT
				var response = await _httpClient.PutAsync(
					$"{_geoserverUrl}/gwc/rest/layers/{fullLayerName}.xml",
					content
				);

				if (response.IsSuccessStatusCode)
				{
					_logger.LogInformation($"✅ Added {fullLayerName} to GWC with grid sets");
					return true;
				}

				var error = await response.Content.ReadAsStringAsync();
				_logger.LogError($"❌ Failed: {error}");
				return false;
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "Error enabling GWC");
				return false;
			}
		}

		/// <summary>
		/// Seed cache cho layer (pre-generate tiles)
		/// </summary>
		public async Task<bool> SeedCacheAsync(string workspace, string layerName, int minZoom = 0, int maxZoom = 12)
		{
			try
			{
				// XML format cho seed request
				var seedRequest = $@"<?xml version=""1.0"" encoding=""UTF-8""?>
<seedRequest>
  <name>{workspace}:{layerName}</name>
  <srs>
    <number>4326</number>
    <number>900913</number>
  </srs>
  <zoomStart>{minZoom}</zoomStart>
  <zoomStop>{maxZoom}</zoomStop>
  <format>image/png</format>
  <type>seed</type>
  <threadCount>2</threadCount>
</seedRequest>";

				var content = new StringContent(seedRequest, Encoding.UTF8, "text/xml");

				var response = await _httpClient.PostAsync(
					$"{_geoserverUrl}/gwc/rest/seed/{workspace}:{layerName}.xml",
					content
				);

				if (response.IsSuccessStatusCode)
				{
					_logger.LogInformation($"✅ Cache seeding started for {workspace}:{layerName} (zoom {minZoom}-{maxZoom})");
					return true;
				}

				var error = await response.Content.ReadAsStringAsync();
				_logger.LogError($"❌ Failed to seed cache: {error}");
				return false;
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "Error seeding cache");
				return false;
			}
		}

		/// <summary>
		/// Truncate cache (xóa cache cũ)
		/// </summary>
		public async Task<bool> TruncateCacheAsync(string workspace, string layerName)
		{
			try
			{
				var response = await _httpClient.DeleteAsync(
					$"{_geoserverUrl}/gwc/rest/layers/{workspace}:{layerName}.json"
				);

				if (response.IsSuccessStatusCode)
				{
					_logger.LogInformation($"✅ Cache truncated for {workspace}:{layerName}");
					return true;
				}

				return false;
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "Error truncating cache");
				return false;
			}
		}

		/// <summary>
		/// Kiểm tra trạng thái cache của layer
		/// </summary>
		public async Task<GwcStatusDto> GetGwcStatusAsync(string workspace, string layerName)
		{
			try
			{
				var response = await _httpClient.GetAsync(
					$"{_geoserverUrl}/gwc/rest/layers/{workspace}:{layerName}.json"
				);

				if (!response.IsSuccessStatusCode)
				{
					return new GwcStatusDto { Enabled = false };
				}

				var content = await response.Content.ReadAsStringAsync();
				var json = JsonDocument.Parse(content);

				var enabled = json.RootElement
					.GetProperty("layer")
					.GetProperty("enabled")
					.GetBoolean();

				return new GwcStatusDto
				{
					Enabled = enabled,
					LayerName = $"{workspace}:{layerName}",
					TileUrl = $"{_geoserverUrl.TrimEnd('/')}/gwc/service/wmts?layer={workspace}:{layerName}&tilematrixset=EPSG:900913&Service=WMTS&Request=GetTile&Version=1.0.0&Format=image/png&TileMatrix=EPSG:900913:{{z}}&TileCol={{x}}&TileRow={{y}}"
				};
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "Error getting GWC status");
				return new GwcStatusDto { Enabled = false };
			}
		}

		/// <summary>
		/// Reload cache configuration
		/// </summary>
		public async Task<bool> ReloadCacheConfigurationAsync()
		{
			try
			{
				var response = await _httpClient.PostAsync(
					$"{_geoserverUrl}/gwc/rest/reload",
					null
				);

				return response.IsSuccessStatusCode;
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "Error reloading cache config");
				return false;
			}
		}

		#endregion

		// SỬA LẠI METHOD PublishDirectRasterAsync để tích hợp GeoWebCache
		public async Task<bool> PublishDirectRasterWithGWCAsync(Layer layer)
		{
			try
			{
				if (string.IsNullOrEmpty(layer.FilePath) || !System.IO.File.Exists(layer.FilePath))
				{
					_logger.LogError($"File not found: {layer.FilePath}");
					return false;
				}

				var workspace = _workspace;
				var safeLayerName = Regex.Replace(layer.Name, @"[^a-zA-Z0-9_]", "_");
				var coverageStoreName = $"store_{safeLayerName}_{layer.Id}";

				// ======================
				// 🔥 1. Upload GeoTIFF trực tiếp
				// ======================
				var uploadUrl = $"{_geoserverUrl}/rest/workspaces/{workspace}/coveragestores/{coverageStoreName}/file.geotiff";

				using var fs = System.IO.File.OpenRead(layer.FilePath);
				var content = new StreamContent(fs);
				content.Headers.ContentType = new MediaTypeHeaderValue("image/tiff");

				var response = await _httpClient.PutAsync(uploadUrl, content);

				if (!response.IsSuccessStatusCode)
				{
					var error = await response.Content.ReadAsStringAsync();
					_logger.LogError($"❌ Upload GeoTIFF failed: {error}");
					return false;
				}

				_logger.LogInformation($"✅ GeoTIFF uploaded: {coverageStoreName}");

				// ======================
				// 2. Tạo style RGB (cải thiện xử lý nền trắng)
				// ======================
			//	await CreateImprovedRGBStyleAsync();

				// ======================
				// 3. Update layer (set style)
				// ======================
				var layerConfig = new
				{
					layer = new
					{
						defaultStyle = new { name = "raster" }
					}
				};

				var json = JsonSerializer.Serialize(layerConfig);
				var layerContent = new StringContent(json, Encoding.UTF8, "application/json");

				await _httpClient.PutAsync(
					$"{_geoserverUrl}/rest/layers/{workspace}:{coverageStoreName}",
					layerContent
				);

				// ======================
				// 🔥 4. BẬT GEO WEBCACHE
				// ======================
				await EnableGeoWebCacheAsync(workspace, safeLayerName);

				// ======================
				// 🔥 5. SEED CACHE (pre-generate tiles)
				// ======================
				// Seed ở zoom level thấp trước, zoom cao có thể seed sau
				await SeedCacheAsync(workspace, safeLayerName, 0, 10);

				// ======================
				// 6. Lưu metadata
				// ======================
				var metadata = new Dictionary<string, object>
				{
					["geoLayerName"] = coverageStoreName,
					["gwcEnabled"] = true,
					["cachedZoomLevels"] = "0-10",
					["gwcUrl"] = $"{_geoserverUrl.TrimEnd('/')}/gwc/service/wmts"
				};

				layer.Metadata = JsonSerializer.Serialize(metadata);
				_layerRepository.Update(layer);
				await _context.SaveChangesAsync();

				_logger.LogInformation($"✅ Raster published with GWC cache: {layer.Name}");
				return true;
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "❌ Error publishing raster with GWC");
				return false;
			}
		}

		/// <summary>
		/// Tạo style RGB cải thiện, xử lý nền trắng
		/// </summary>
		private async Task CreateImprovedRGBStyleAsync()
		{
			var styleName = "raster_rgb_style_improved";

			// Kiểm tra style đã tồn tại
			var checkResponse = await _httpClient.GetAsync($"{_geoserverUrl}/rest/styles/{styleName}.json");
			if (checkResponse.IsSuccessStatusCode)
			{
				_logger.LogInformation($"Style {styleName} already exists");
				return;
			}

			// SLD với xử lý nền trắng và transparency
			var sldContent = @"<?xml version=""1.0"" encoding=""UTF-8""?>
<StyledLayerDescriptor version=""1.0.0"" 
    xmlns=""http://www.opengis.net/sld"" 
    xmlns:ogc=""http://www.opengis.net/ogc"">
  <NamedLayer>
    <Name>raster_rgb_improved</Name>
    <UserStyle>
      <Title>RGB Raster with Transparency</Title>
      <FeatureTypeStyle>
        <Rule>
          <RasterSymbolizer>
            <Opacity>1.0</Opacity>
            <ChannelSelection>
              <RedChannel>
                <SourceChannelName>1</SourceChannelName>
              </RedChannel>
              <GreenChannel>
                <SourceChannelName>2</SourceChannelName>
              </GreenChannel>
              <BlueChannel>
                <SourceChannelName>3</SourceChannelName>
              </BlueChannel>
            </ChannelSelection>
            <ColorMap>
              <ColorMapEntry color=""#000000"" quantity=""0"" opacity=""0"" />
              <ColorMapEntry color=""#FFFFFF"" quantity=""255"" opacity=""1"" />
            </ColorMap>
          </RasterSymbolizer>
        </Rule>
      </FeatureTypeStyle>
    </UserStyle>
  </NamedLayer>
</StyledLayerDescriptor>";

			var content = new StringContent(sldContent, Encoding.UTF8, "application/vnd.ogc.sld+xml");
			var response = await _httpClient.PostAsync($"{_geoserverUrl}/rest/styles?name={styleName}", content);

			if (response.IsSuccessStatusCode)
			{
				_logger.LogInformation($"✅ Style created: {styleName}");
			}
			else
			{
				var error = await response.Content.ReadAsStringAsync();
				_logger.LogError($"❌ Failed to create style: {error}");
			}
		}

		/// <summary>
		/// Lấy tile URL đã cache (có thể dùng cho client)
		/// </summary>
		public string GetCachedTileUrl(string workspace, string layerName, int z, int x, int y)
		{
			return $"{_geoserverUrl.TrimEnd('/')}/gwc/service/wmts?" +
				   $"layer={workspace}:{layerName}" +
				   $"&tilematrixset=EPSG:900913" +
				   $"&Service=WMTS" +
				   $"&Request=GetTile" +
				   $"&Version=1.0.0" +
				   $"&Format=image/png" +
				   $"&TileMatrix=EPSG:900913:{z}" +
				   $"&TileCol={x}" +
				   $"&TileRow={y}";
		}

		// DTO cho GeoWebCache status
		public class GwcStatusDto
		{
			public bool Enabled { get; set; }
			public string LayerName { get; set; }
			public string TileUrl { get; set; }
			public int CachedTileCount { get; set; }
			public long CacheSizeBytes { get; set; }
		}
		public async Task<GeoserverLayerResponseDto> GetLayerDetailAsync3(long layerId)
		{
			try
			{
				var layer = _layerRepository.Get(false, x => x.Id == layerId);
				if (layer == null) return null;

				var isRaster = layer.LayerType?.ToUpper() == "RASTER";

				// 🔥 QUAN TRỌNG: lấy đúng tên layer trên GeoServer
				var safeLayerName = Regex.Replace(layer.Name, @"[^a-zA-Z0-9_]", "_");
				var geoLayerName = isRaster
					? $"store_{safeLayerName}_{layer.Id}"
					: layer.Name;

				// ======================
				// Bounds (fallback nếu raster không có feature)
				// ======================
				double[] bounds;

				try
				{
					bounds = await GetLayerBoundsAsync(layerId);
				}
				catch
				{
					// fallback cho raster
					bounds = new double[] { 0, 0, 0, 0 };
				}

				var center = new double[]
				{
			(bounds[0] + bounds[2]) / 2,
			(bounds[1] + bounds[3]) / 2
				};

				var featureCount = isRaster
					? 1
					: _featureRepository.Gets(false, x => x.LayerId == layerId).Count();

				var geomType = "Raster";

				if (!isRaster)
				{
					var sampleFeature = _featureRepository
						.Gets(false, x => x.LayerId == layerId && x.Geom != null)
						.FirstOrDefault();

					if (sampleFeature?.Geom != null)
					{
						geomType = sampleFeature.Geom.GeometryType;
					}
				}

				// ======================
				// URL chuẩn GeoServer
				// ======================
				var baseUrl = _geoserverUrl.TrimEnd('/');

				var wmsUrl = $"{baseUrl}/{_workspace}/wms?" +
							 $"service=WMS&version=1.1.1&request=GetMap" +
							 $"&layers={_workspace}:{geoLayerName}" +
							 $"&format=image/png&transparent=true";

				var tileUrl = $"/geoserver/{_workspace}/wms?" +
							  $"service=WMS&version=1.1.1&request=GetMap" +
							  $"&layers={_workspace}:{geoLayerName}" +
							  $"&format=image/png&transparent=true" +
							  $"&bbox={{bbox-epsg-3857}}&width=256&height=256&srs=EPSG:3857";

				// ======================
				// 🔥 THÊM GEO WEBCACHE INFO
				// ======================
				GwcInfoDto gwcInfo = null;

				if (isRaster)
				{
					try
					{
						// 🔥 QUAN TRỌNG: Dùng đúng tên coverage store, không phải safeLayerName
						var coverageStoreName = $"store_{safeLayerName}_{layer.Id}";
						gwcInfo = await GetGwcInfoAsync(_workspace, coverageStoreName);
					}
					catch (Exception ex)
					{
						_logger.LogWarning($"Could not get GWC info for  {ex.Message}");
					}
				}

				return new GeoserverLayerResponseDto
				{
					Id = layer.Id.ToString(),

					ResourceTypeCode = isRaster ? "TRUC_GIAO" :
						(layer.LayerType?.ToUpper() == "POINTCLOUD" ? "PC" : "VECTOR"),

					ResourceTypeName = isRaster
						? "Ảnh trực giao"
						: $"Lớp {geomType}",

					Size = (featureCount * 1024).ToString(),
					Status = "FINISHED",

					CreatedAt = DateTime.UtcNow,
					CreatedBy = "system",
					UpdatedAt = DateTime.UtcNow,
					UpdatedBy = "system",

					Bounds = bounds,
					Center = center,

					MinZoom = 0,
					MaxZoom = 22,

					FileName = isRaster
						? $"{geoLayerName}.tif"
						: $"{layer.Name}.geojson",

					Description = layer.Description ?? $"Layer {layer.Name}",

					Url = wmsUrl,
					PathSegment = tileUrl,

					Proj4 = layer.Srs switch
					{
						"EPSG:4326" => "+proj=longlat +datum=WGS84 +no_defs",
						"EPSG:3857" => "+proj=merc +a=6378137 +b=6378137 +lat_ts=0 +lon_0=0 +x_0=0 +y_0=0 +k=1 +units=m +nadgrids=@null +wktext +no_defs",
						_ => "+proj=longlat +datum=WGS84 +no_defs"
					},

					// 🔥 THÊM GWC INFO VÀO RESPONSE
					GwcInfo = gwcInfo
				};
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, $"❌ Error getting layer detail for {layerId}");
				return null;
			}
		}

		// ======================
		// THÊM METHOD LẤY GWC INFO
		// ======================
		public static double[] Vn2000ToWgs84(double[] bounds)
		{
			// bounds: [minX, minY, maxX, maxY]

			// 🔥 Define source (EPSG:9215 - VN2000 TM)
			var csFactory = new CoordinateSystemFactory();

			var source = csFactory.CreateFromWkt(
				@"PROJCS[""VN2000"",
            GEOGCS[""VN2000"",
                DATUM[""D_Vietnam_2000"",
                    SPHEROID[""WGS_1984"",6378137,298.257223563]],
                PRIMEM[""Greenwich"",0],
                UNIT[""Degree"",0.0174532925199433]],
            PROJECTION[""Transverse_Mercator""],
            PARAMETER[""latitude_of_origin"",0],
            PARAMETER[""central_meridian"",105],
            PARAMETER[""scale_factor"",0.9999],
            PARAMETER[""false_easting"",500000],
            PARAMETER[""false_northing"",0],
            UNIT[""Meter"",1]]"
			);

			// 🔥 Target (WGS84)
			var target = GeographicCoordinateSystem.WGS84;

			var transform = new CoordinateTransformationFactory()
				.CreateFromCoordinateSystems(source, target);

			// 🔁 Transform 2 điểm
			var min = transform.MathTransform.Transform(new[] { bounds[0], bounds[1] });
			var max = transform.MathTransform.Transform(new[] { bounds[2], bounds[3] });

			return new double[]
			{
		min[0], min[1], // lon, lat
        max[0], max[1]
			};
		}
		/// <summary>
		/// Lấy thông tin GeoWebCache cho layer
		/// </summary>
		private async Task<GwcInfoDto> GetGwcInfoAsync(string workspace, string layerName)
		{
			try
			{
				var fullLayerName = $"{workspace}:{layerName}";

				// Kiểm tra GWC status
				var gwcResponse = await _httpClient.GetAsync($"{_geoserverUrl}/gwc/rest/layers/{fullLayerName}.json");

				if (!gwcResponse.IsSuccessStatusCode)
				{
					return new GwcInfoDto
					{
						Enabled = false,
						Message = "GeoWebCache chưa được bật cho layer này"
					};
				}

				// Đọc thông tin từ response
				var content = await gwcResponse.Content.ReadAsStringAsync();
				var json = JsonDocument.Parse(content);

				var cachedZoomLevels = new List<int>();

				bool enabled = false;

				// 🔥 Sửa: tìm "GeoServerLayer" thay vì "layer"
				if (json.RootElement.TryGetProperty("GeoServerLayer", out var layerElement))
				{
					if (layerElement.TryGetProperty("enabled", out var enabledElement))
					{
						enabled = enabledElement.GetBoolean();
					}
				}

				if (!enabled)
				{
					return new GwcInfoDto
					{
						Enabled = false,
						CachedZoomLevels = Enumerable.Range(0, 13).ToList(),
						Message = "GeoWebCache đã được cấu hình nhưng chưa bật"
					};
				}

				// Kiểm tra xem có tile cache thực tế không
				var testTileUrl = $"{_geoserverUrl}/{_workspace}/wms?" +
			  $"service=WMS&request=GetMap&layers={fullLayerName}" +
			  $"&bbox=...&width=256&height=256&srs=EPSG:4326&format=image/png";

				var tileResponse = await _httpClient.GetAsync(testTileUrl);
				bool hasCache = tileResponse.IsSuccessStatusCode;

				string cacheStatus = hasCache ? "CACHED" : "ENABLED_NO_CACHE";

				return new GwcInfoDto
				{
					Enabled = true,
					LayerName = fullLayerName,
					CacheStatus = cacheStatus,
					Message = hasCache ? "Cache đã được tạo" : "GWC đã bật nhưng chưa có cache",

					// Các URL cho WMTS
					WmtsGetCapabilitiesUrl = $"{_geoserverUrl.TrimEnd('/')}/gwc/service/wmts?REQUEST=GetCapabilities",
					WmtsTileUrl = $"{_geoserverUrl.TrimEnd('/')}/gwc/service/wmts?" +
								  $"layer={fullLayerName}" +
								  $"&tilematrixset=EPSG:900913" +
								  $"&Service=WMTS" +
								  $"&Request=GetTile" +
								  $"&Version=1.0.0" +
								  $"&Format=image/png" +
								  $"&TileMatrix=EPSG:900913:{{z}}" +
								  $"&TileCol={{x}}" +
								  $"&TileRow={{y}}",
					CachedZoomLevels = Enumerable.Range(14, 8).ToList(),
					// URL cho TMS
					TmsTileUrl = $"{_geoserverUrl.TrimEnd('/')}/gwc/service/tms/1.0.0/" +
								$"{fullLayerName}@EPSG%3A900913@png/{{z}}/{{x}}/{{y}}.png",

					// Grid sets
					AvailableGridSets = new[] { "EPSG:4326", "EPSG:900913" },
					Formats = new[] { "image/png", "image/png8", "image/jpeg" }
				};
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "Error getting GWC info");
				return new GwcInfoDto
				{
					Enabled = false,
					Message = $"Không thể lấy thông tin GWC: {ex.Message}"
				};
			}
		}

		/// <summary>
		/// Lấy thông tin về cache tiles
		/// </summary>
		private async Task<GwcTileInfoDto> GetGwcTileInfoAsync(string workspace, string layerName)
		{
			try
			{
				// Lấy thông tin từ GWC REST API
				var response = await _httpClient.GetAsync(
					$"{_geoserverUrl}/gwc/rest/layers/{workspace}:{layerName}.json"
				);

				if (!response.IsSuccessStatusCode)
				{
					return new GwcTileInfoDto
					{
						Status = "Not Configured",
						CachedZoomLevels = new List<int>(),
						EstimatedTileCount = 0
					};
				}

				var content = await response.Content.ReadAsStringAsync();
				var json = JsonDocument.Parse(content);

				var cachedZoomLevels = new List<int>();

				// Parse thông tin từ response
				if (json.RootElement.TryGetProperty("layer", out var layerElement))
				{
					if (layerElement.TryGetProperty("grids", out var grids))
					{
						// Đọc zoom levels đã cache
						// (Cấu trúc JSON phụ thuộc vào phiên bản GeoServer)
					}
				}

				// Tính số tile ước tính dựa trên bounds và zoom levels
				var bounds = await GetLayerBoundsFromGeoserverAsync(workspace, layerName);
				var estimatedTiles = 0;

				for (int z = 0; z <= 12; z++)
				{
					estimatedTiles += EstimateTileCountForZoom(bounds, z);
				}

				return new GwcTileInfoDto
				{
					Status = "Active",
					CachedZoomLevels = Enumerable.Range(0, 13).ToList(), // Giả sử đã cache 0-12
					EstimatedTileCount = estimatedTiles
				};
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "Error getting tile info");
				return new GwcTileInfoDto
				{
					Status = "Error",
					CachedZoomLevels = new List<int>(),
					EstimatedTileCount = 0
				};
			}
		}

		/// <summary>
		/// Lấy bounds của layer từ GeoServer
		/// </summary>
		private async Task<double[]> GetLayerBoundsFromGeoserverAsync(string workspace, string layerName)
		{
			try
			{
				var response = await _httpClient.GetAsync(
					$"{_geoserverUrl}/rest/layers/{workspace}:{layerName}.json"
				);

				if (response.IsSuccessStatusCode)
				{
					var content = await response.Content.ReadAsStringAsync();
					var json = JsonDocument.Parse(content);

					if (json.RootElement.TryGetProperty("layer", out var layerElement))
					{
						if (layerElement.TryGetProperty("resource", out var resource))
						{
							if (resource.TryGetProperty("nativeBoundingBox", out var bbox))
							{
								var minx = bbox.GetProperty("minx").GetDouble();
								var miny = bbox.GetProperty("miny").GetDouble();
								var maxx = bbox.GetProperty("maxx").GetDouble();
								var maxy = bbox.GetProperty("maxy").GetDouble();

								return new[] { minx, miny, maxx, maxy };
							}
						}
					}
				}

				return new double[] { -180, -90, 180, 90 };
			}
			catch
			{
				return new double[] { -180, -90, 180, 90 };
			}
		}

		/// <summary>
		/// Ước tính số tile cho một zoom level
		/// </summary>
		private int EstimateTileCountForZoom(double[] bounds, int zoom)
		{
			try
			{
				// Công thức tính số tile dựa trên bounds và zoom level
				// Giả sử sử dụng grid EPSG:900913 (Web Mercator)

				var minX = bounds[0];
				var minY = bounds[1];
				var maxX = bounds[2];
				var maxY = bounds[3];

				// Chuyển đổi sang Web Mercator nếu cần
				if (Math.Abs(minX) <= 180 && Math.Abs(maxX) <= 180)
				{
					// Chuyển từ WGS84 sang Web Mercator
					minX = minX * 111319.9;
					maxX = maxX * 111319.9;
					minY = Math.Log(Math.Tan((90 + minY) * Math.PI / 360)) * 6378137;
					maxY = Math.Log(Math.Tan((90 + maxY) * Math.PI / 360)) * 6378137;
				}

				var tileSize = 256;
				var initialResolution = 156543.03392804097;
				var resolution = initialResolution / Math.Pow(2, zoom);

				var tileColMin = (int)Math.Floor((minX + 20037508.34) / (tileSize * resolution));
				var tileColMax = (int)Math.Floor((maxX + 20037508.34) / (tileSize * resolution));
				var tileRowMin = (int)Math.Floor((20037508.34 - maxY) / (tileSize * resolution));
				var tileRowMax = (int)Math.Floor((20037508.34 - minY) / (tileSize * resolution));

				var cols = tileColMax - tileColMin + 1;
				var rows = tileRowMax - tileRowMin + 1;

				return cols * rows;
			}
			catch
			{
				// Fallback: ước tính theo công thức đơn giản
				return (int)Math.Pow(4, zoom);
			}
		}

		// ======================
		// DTOs CHO GWC
		// ======================

		

		public class GwcTileInfoDto
		{
			public string Status { get; set; }
			public List<int> CachedZoomLevels { get; set; }
			public int EstimatedTileCount { get; set; }
		}

		// CẬP NHẬT GeoserverLayerResponseDto (nếu chưa có)
		/*public class GeoserverLayerResponseDto
		{
			public string Id { get; set; }
			public string ResourceTypeCode { get; set; }
			public string ResourceTypeName { get; set; }
			public string Size { get; set; }
			public string Status { get; set; }
			public DateTime CreatedAt { get; set; }
			public string CreatedBy { get; set; }
			public DateTime UpdatedAt { get; set; }
			public string UpdatedBy { get; set; }
			public double[] Bounds { get; set; }
			public double[] Center { get; set; }
			public int MinZoom { get; set; }
			public int MaxZoom { get; set; }
			public string FileName { get; set; }
			public string Description { get; set; }
			public string Url { get; set; }
			public string PathSegment { get; set; }
			public string Proj4 { get; set; }

			// 🔥 THÊM GWC INFO
			public GwcInfoDto GwcInfo { get; set; }
		}*/
		public async Task<bool> SeedCacheAsync1(long layerId, int minZoom = 0, int maxZoom = 12)
		{
			try
			{
				var layer = _layerRepository.Get(false, x => x.Id == layerId);
				if (layer == null) return false;

				var safeLayerName = Regex.Replace(layer.Name, @"[^a-zA-Z0-9_]", "_");
				var coverageStoreName = $"store_{safeLayerName}_{layer.Id}";
				var fullLayerName = $"{_workspace}:{coverageStoreName}";

				_logger.LogInformation($"Seeding cache for {fullLayerName}");

				// 1. Enable GWC
				var gwcEnabled = await EnableGeoWebCacheAsync(_workspace, coverageStoreName);
				if (!gwcEnabled)
				{
					_logger.LogError("Failed to enable GWC");
					return false;
				}

				// 2. ĐỢI GEO SERVER XỬ LÝ CẤU HÌNH
				await Task.Delay(3000);

				// 3. KIỂM TRA LẠI LAYER TRONG GWC
				var checkUrl = $"{_geoserverUrl}/gwc/rest/layers/{fullLayerName}.json";
				var checkResponse = await _httpClient.GetAsync(checkUrl);

				if (!checkResponse.IsSuccessStatusCode)
				{
					_logger.LogError($"Layer still not in GWC after enable");
					return false;
				}

				var checkContent = await checkResponse.Content.ReadAsStringAsync();
				_logger.LogInformation($"GWC Layer config: {checkContent}");

				// 4. LẤY DANH SÁCH GRID SET CỦA LAYER
				var gridSets = await GetLayerGridSetsAsync(fullLayerName);
				_logger.LogInformation($"Grid sets for layer: {string.Join(", ", gridSets)}");

				if (gridSets.Count == 0)
				{
					_logger.LogError("No grid sets configured for this layer");
					return false;
				}

				// 5. CHỌN GRID SET ĐẦU TIÊN CÓ SẴN
				var selectedGridSet = gridSets.Contains("EPSG:900913") ? "EPSG:900913" : gridSets[0];
				_logger.LogInformation($"Using grid set: {selectedGridSet}");
				// 🔥 KHÔNG CẦN KIỂM TRA GWC NỮA, VÌ LAYER ĐÃ CÓ TRONG UI
				// Chỉ cần seed trực tiếp

				var seedRequest = $@"<?xml version=""1.0"" encoding=""UTF-8""?>
<seedRequest>
  <name>{fullLayerName}</name>
  <gridSetId>EPSG:900913</gridSetId>
  <zoomStart>{minZoom}</zoomStart>
  <zoomStop>{maxZoom}</zoomStop>
  <format>image/png</format>
  <type>seed</type>
  <threadCount>2</threadCount>
</seedRequest>";

				var content = new StringContent(seedRequest, Encoding.UTF8, "text/xml");
				var response = await _httpClient.PostAsync(
					$"{_geoserverUrl}/gwc/rest/seed/{fullLayerName}.xml",
					content
				);

				if (response.IsSuccessStatusCode)
				{
					_logger.LogInformation($"✅ Seed cache started for {fullLayerName}");
					return true;
				}

				var error = await response.Content.ReadAsStringAsync();
				_logger.LogError($"❌ Seed failed: {error}");

				// 🔥 NẾU VẪN LỖI, THỬ DÙNG GRID SET KHÁC
				if (error.Contains("Unknown grid set"))
				{
					_logger.LogInformation("Trying with EPSG:4326...");
					var seedRequest2 = $@"<?xml version=""1.0"" encoding=""UTF-8""?>
<seedRequest>
  <name>{fullLayerName}</name>
  <gridSetId>EPSG:4326</gridSetId>
  <zoomStart>{minZoom}</zoomStart>
  <zoomStop>{maxZoom}</zoomStop>
  <format>image/png</format>
  <type>seed</type>
  <threadCount>2</threadCount>
</seedRequest>";

					var content2 = new StringContent(seedRequest2, Encoding.UTF8, "text/xml");
					var response2 = await _httpClient.PostAsync(
						$"{_geoserverUrl}/gwc/rest/seed/{fullLayerName}.xml",
						content2
					);

					if (response2.IsSuccessStatusCode)
					{
						_logger.LogInformation($"✅ Seed cache started with EPSG:4326");
						return true;
					}

					var error2 = await response2.Content.ReadAsStringAsync();
					_logger.LogError($"❌ Seed failed with EPSG:4326: {error2}");
				}

				return false;
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "Seed error");
				return false;
			}
		}
		public async Task<bool> SeedCacheAsync(long layerId, int minZoom = 0, int maxZoom = 12)
		{
			try
			{
				var layer = _layerRepository.Get(false, x => x.Id == layerId);
				if (layer == null) return false;

				var safeLayerName = Regex.Replace(layer.Name, @"[^a-zA-Z0-9_]", "_");
				var coverageStoreName = $"store_{safeLayerName}_{layer.Id}";
				var fullLayerName = $"{_workspace}:{coverageStoreName}";

				_logger.LogInformation($"Seeding cache for {fullLayerName}");

				// 1. Enable GWC với cấu hình đầy đủ
				var gwcEnabled = await EnableGeoWebCacheAsync(_workspace, coverageStoreName);
				if (!gwcEnabled)
				{
					_logger.LogError("Failed to enable GWC");
					return false;
				}

				// 2. Đợi GeoServer xử lý cấu hình
				await Task.Delay(3000);

				// 3. Lấy bounds của layer để xác định gridSet phù hợp
			//	var bounds = await GetLayerBoundsAsync(fullLayerName);
				var bounds1 = await GetLayerBoundsAsync(_workspace, coverageStoreName);
				var bounds = $"{bounds1[0]},{bounds1[1]},{bounds1[2]},{bounds1[3]}";
				_logger.LogInformation($"Layer bounds: {bounds}");

				// 4. Xác định gridSet phù hợp dựa trên bounds
				var selectedGridSet = DetermineBestGridSet(bounds);
				_logger.LogInformation($"Selected grid set: {selectedGridSet}");

				// 5. Seed cache với gridSet phù hợp
				var success = await SeedWithGridSet(fullLayerName, selectedGridSet, minZoom, maxZoom);

				if (success)
				{
					_logger.LogInformation($"✅ Seed cache started for {fullLayerName} with {selectedGridSet}");
					return true;
				}

				// 6. Nếu thất bại, thử gridSet còn lại
				var fallbackGridSet = selectedGridSet == "EPSG:4326" ? "EPSG:900913" : "EPSG:4326";
				_logger.LogInformation($"Trying fallback grid set: {fallbackGridSet}");

				return await SeedWithGridSet(fullLayerName, fallbackGridSet, minZoom, maxZoom);
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "Seed error");
				return false;
			}
		}

		private async Task<bool> SeedWithGridSet(string fullLayerName, string gridSet, int minZoom, int maxZoom)
		{
			try
			{
				var seedRequest = $@"<?xml version=""1.0"" encoding=""UTF-8""?>
<seedRequest>
  <name>{fullLayerName}</name>
  <gridSetId>{gridSet}</gridSetId>
  <zoomStart>{minZoom}</zoomStart>
  <zoomStop>{maxZoom}</zoomStop>
  <format>image/png</format>
  <type>seed</type>
  <threadCount>2</threadCount>
</seedRequest>";

				var content = new StringContent(seedRequest, Encoding.UTF8, "text/xml");
				var response = await _httpClient.PostAsync(
					$"{_geoserverUrl}/gwc/rest/seed/{fullLayerName}.xml",
					content
				);

				if (response.IsSuccessStatusCode)
				{
					_logger.LogInformation($"✅ Seed started with {gridSet}");
					return true;
				}

				var error = await response.Content.ReadAsStringAsync();
				_logger.LogError($"❌ Seed failed with {gridSet}: {error}");
				return false;
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, $"Error seeding with {gridSet}");
				return false;
			}
		}

		private async Task<string> GetLayerBoundsAsync(string fullLayerName)
		{
			try
			{
				// Lấy thông tin layer từ GeoServer
				var response = await _httpClient.GetAsync($"{_geoserverUrl}/rest/layers/{fullLayerName}.json");
				if (!response.IsSuccessStatusCode) return null;

				var content = await response.Content.ReadAsStringAsync();
				var json = JsonDocument.Parse(content);

				if (json.RootElement.TryGetProperty("layer", out var layer))
				{
					if (layer.TryGetProperty("resource", out var resource))
					{
						if (resource.TryGetProperty("nativeBoundingBox", out var bbox))
						{
							var minx = bbox.GetProperty("minx").GetDouble();
							var miny = bbox.GetProperty("miny").GetDouble();
							var maxx = bbox.GetProperty("maxx").GetDouble();
							var maxy = bbox.GetProperty("maxy").GetDouble();

							return $"{minx},{miny},{maxx},{maxy}";
						}
					}
				}
				return null;
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "Error getting layer bounds");
				return null;
			}
		}

		private string DetermineBestGridSet(string bounds)
		{
			if (string.IsNullOrEmpty(bounds)) return "EPSG:4326"; // Mặc định

			var parts = bounds.Split(',');
			if (parts.Length != 4) return "EPSG:4326";

			if (double.TryParse(parts[0], out var minx) &&
				double.TryParse(parts[2], out var maxx))
			{
				// Nếu giá trị nằm trong khoảng kinh độ (-180 đến 180) -> dùng EPSG:4326
				if (minx >= -180 && maxx <= 180)
				{
					return "EPSG:4326";
				}

				// Nếu giá trị lớn (Web Mercator) -> dùng EPSG:900913
				if (minx > 1000000 || maxx > 1000000)
				{
					return "EPSG:900913";
				}
			}

			return "EPSG:4326"; // Mặc định
		}

		// 🔥 THÊM METHOD LẤY DANH SÁCH GRID SET
		/// <summary>
		/// Áp dụng style xóa nền trắng cho layer raster
		/// </summary>
		public async Task<bool> ApplyTransparentStyleAsync(long layerId)
		{
			try
			{
				var layer = _layerRepository.Get(false, x => x.Id == layerId);
				if (layer == null) return false;

				var isRaster = layer.LayerType?.ToUpper() == "RASTER";
				if (!isRaster) return false;

				var safeLayerName = Regex.Replace(layer.Name, @"[^a-zA-Z0-9_]", "_");
				var coverageStoreName = $"store_{safeLayerName}_{layer.Id}";
				var fullLayerName = $"{_workspace}:{coverageStoreName}";
				var styleName = "raster_transparent_style";

				// 1. Tạo style xóa nền trắng
				var sldContent = @"<?xml version=""1.0"" encoding=""UTF-8""?>
<StyledLayerDescriptor version=""1.0.0"" xmlns=""http://www.opengis.net/sld"" xmlns:ogc=""http://www.opengis.net/ogc"">
  <NamedLayer>
    <Name>raster_transparent</Name>
    <UserStyle>
      <Title>Raster with Transparency</Title>
      <FeatureTypeStyle>
        <Rule>
          <RasterSymbolizer>
            <Opacity>1.0</Opacity>
            <ChannelSelection>
              <RedChannel><SourceChannelName>1</SourceChannelName></RedChannel>
              <GreenChannel><SourceChannelName>2</SourceChannelName></GreenChannel>
              <BlueChannel><SourceChannelName>3</SourceChannelName></BlueChannel>
            </ChannelSelection>
            <ColorMap>
              <ColorMapEntry color=""#000000"" quantity=""0"" opacity=""0""/>
              <ColorMapEntry color=""#FFFFFF"" quantity=""255"" opacity=""1""/>
            </ColorMap>
          </RasterSymbolizer>
        </Rule>
      </FeatureTypeStyle>
    </UserStyle>
  </NamedLayer>
</StyledLayerDescriptor>";

				// Kiểm tra style đã tồn tại chưa
				var checkStyle = await _httpClient.GetAsync($"{_geoserverUrl}/rest/styles/{styleName}.json");
				if (!checkStyle.IsSuccessStatusCode)
				{
					var content = new StringContent(sldContent, Encoding.UTF8, "application/vnd.ogc.sld+xml");
					var createResponse = await _httpClient.PostAsync($"{_geoserverUrl}/rest/styles?name={styleName}", content);
					if (!createResponse.IsSuccessStatusCode)
					{
						var error = await createResponse.Content.ReadAsStringAsync();
						_logger.LogError($"Create style failed: {error}");
						return false;
					}
					_logger.LogInformation($"Style {styleName} created");
				}

				// 2. Gán style cho layer
				var payload = new { layer = new { defaultStyle = new { name = styleName } } };
				var json = JsonSerializer.Serialize(payload);
				var layerContent = new StringContent(json, Encoding.UTF8, "application/json");

				var response = await _httpClient.PutAsync(
					$"{_geoserverUrl}/rest/layers/{fullLayerName}",
					layerContent
				);

				if (response.IsSuccessStatusCode)
				{
					_logger.LogInformation($"✅ Transparent style applied to {coverageStoreName}");

					// 🔥 CHỈ XÓA CACHE, KHÔNG XÓA LAYER KHỎI GWC
					await ClearCacheOnlyAsync(_workspace, coverageStoreName);

					return true;
				}

				var errorMsg = await response.Content.ReadAsStringAsync();
				_logger.LogError($"Apply style failed: {errorMsg}");
				return false;
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "Error applying transparent style");
				return false;
			}
		}

		/// <summary>
		/// Chỉ xóa cache, giữ nguyên cấu hình GWC (gridSubsets)
		/// </summary>
		private async Task<bool> ClearCacheOnlyAsync(string workspace, string layerName)
		{
			try
			{
				var fullLayerName = $"{workspace}:{layerName}";

				// Dùng seed request với type = truncate để xóa cache
				var truncateRequest = $@"<?xml version=""1.0"" encoding=""UTF-8""?>
<seedRequest>
  <name>{fullLayerName}</name>
  <type>truncate</type>
</seedRequest>";

				var content = new StringContent(truncateRequest, Encoding.UTF8, "text/xml");
				var response = await _httpClient.PostAsync(
					$"{_geoserverUrl}/gwc/rest/seed/{fullLayerName}.xml",
					content
				);

				if (response.IsSuccessStatusCode)
				{
					_logger.LogInformation($"✅ Cache cleared for {fullLayerName}");
					return true;
				}

				var error = await response.Content.ReadAsStringAsync();
				_logger.LogWarning($"Clear cache warning: {error}");
				return false;
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "Error clearing cache");
				return false;
			}
		}
		private async Task<List<string>> GetLayerGridSetsAsync(string fullLayerName)
		{
			try
			{
				var response = await _httpClient.GetAsync($"{_geoserverUrl}/gwc/rest/layers/{fullLayerName}.json");
				if (!response.IsSuccessStatusCode) return new List<string>();

				var content = await response.Content.ReadAsStringAsync();
				var json = JsonDocument.Parse(content);

				var gridSets = new List<string>();

				// Tìm gridSubsets hoặc grids
				if (json.RootElement.TryGetProperty("GeoServerLayer", out var layer))
				{
					if (layer.TryGetProperty("gridSubsets", out var subsets))
					{
						foreach (var subset in subsets.EnumerateArray())
						{
							if (subset.TryGetProperty("gridSetName", out var name))
							{
								gridSets.Add(name.GetString());
							}
						}
					}
					else if (layer.TryGetProperty("grids", out var grids))
					{
						foreach (var grid in grids.EnumerateArray())
						{
							gridSets.Add(grid.GetString());
						}
					}
				}

				return gridSets;
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "Error getting layer grid sets");
				return new List<string>();
			}
		}
		public async Task<bool> RemoveWhiteBackgroundAsync(long layerId)
		{
			try
			{
				var layer = _layerRepository.Get(false, x => x.Id == layerId);
				if (layer == null) return false;

				var safeLayerName = Regex.Replace(layer.Name, @"[^a-zA-Z0-9_]", "_");
				var coverageStoreName = $"store_{safeLayerName}_{layer.Id}";
				var styleName = "raster_transparent_style";

				// Style xóa nền trắng
				var sldContent = @"<?xml version=""1.0"" encoding=""UTF-8""?>
<StyledLayerDescriptor version=""1.0.0"" xmlns=""http://www.opengis.net/sld"">
  <NamedLayer>
    <Name>raster_transparent</Name>
    <UserStyle>
      <FeatureTypeStyle>
        <Rule>
          <RasterSymbolizer>
            <ChannelSelection>
              <RedChannel><SourceChannelName>1</SourceChannelName></RedChannel>
              <GreenChannel><SourceChannelName>2</SourceChannelName></GreenChannel>
              <BlueChannel><SourceChannelName>3</SourceChannelName></BlueChannel>
            </ChannelSelection>
            <ColorMap>
              <ColorMapEntry color=""#FFFFFF"" quantity=""255"" opacity=""0""/>
            </ColorMap>
          </RasterSymbolizer>
        </Rule>
      </FeatureTypeStyle>
    </UserStyle>
  </NamedLayer>
</StyledLayerDescriptor>";

				// Tạo style
				var checkStyle = await _httpClient.GetAsync($"{_geoserverUrl}/rest/styles/{styleName}.json");
				if (!checkStyle.IsSuccessStatusCode)
				{
					var content = new StringContent(sldContent, Encoding.UTF8, "application/vnd.ogc.sld+xml");
					var createResponse = await _httpClient.PostAsync($"{_geoserverUrl}/rest/styles?name={styleName}", content);
					if (!createResponse.IsSuccessStatusCode)
					{
						var error = await createResponse.Content.ReadAsStringAsync();
						_logger.LogError($"Create style failed: {error}");
						return false;
					}
				}

				// Gán style cho layer
				var payload = new { layer = new { defaultStyle = new { name = styleName } } };
				var json = JsonSerializer.Serialize(payload);
				var layerContent = new StringContent(json, Encoding.UTF8, "application/json");

				var response = await _httpClient.PutAsync(
					$"{_geoserverUrl}/rest/layers/{_workspace}:{coverageStoreName}",
					layerContent
				);

				if (response.IsSuccessStatusCode)
				{
					_logger.LogInformation($"✅ White background removed for {coverageStoreName}");

					// Xóa cache cũ để áp dụng style mới
					await ClearCacheOnlyAsync(_workspace, coverageStoreName);

					return true;
				}

				return false;
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "Error removing white background");
				return false;
			}
		}
		public async Task<GeoserverLayerResponseDto> GetLayerDetailAsync(long layerId)
		{
			try
			{
				var layer = _layerRepository.Get(false, x => x.Id == layerId);
				if (layer == null) return null;

				var isRaster = layer.LayerType?.ToUpper() == "RASTER";
				var safeLayerName = Regex.Replace(layer.Name, @"[^a-zA-Z0-9_]", "_");
				var geoLayerName = isRaster ? $"store_{safeLayerName}_{layer.Id}" : layer.Name;

				// ======================
				// 🔥 LẤY BOUNDS THỰC TẾ TỪ GEOSERVER
				// ======================
				double[] bounds;
				var realBounds = await GetTileCacheBoundsAsync(_workspace, geoLayerName);

				if (realBounds != null && realBounds[0] != realBounds[2])
				{
					bounds = realBounds;
					_logger.LogInformation($"Real bounds from GeoServer: [{bounds[0]}, {bounds[1]}, {bounds[2]}, {bounds[3]}]");

					// 🔥 CHUYỂN BOUNDS VỀ WGS84 NẾU KHÔNG PHẢI EPSG:4326
					/*var sourceSrs = "EPSG:3857";
					if (sourceSrs != "EPSG:4326")
					{
						bounds = Vn2000ToWgs84(bounds);
						_logger.LogInformation($"Bounds converted to WGS84: [{bounds[0]}, {bounds[1]}, {bounds[2]}, {bounds[3]}]");
					}*/
				}
				else
				{
					try
					{
						bounds = await GetLayerBoundsAsync(layerId);
					}
					catch
					{
						bounds = new double[] { 105, 18, 106, 20 };
					}
					_logger.LogWarning($"Using fallback bounds: [{bounds[0]}, {bounds[1]}, {bounds[2]}, {bounds[3]}]");
				}

				var center = new double[]
				{
			(bounds[0] + bounds[2]) / 2,
			(bounds[1] + bounds[3]) / 2
				};

				var featureCount = isRaster ? 1 : _featureRepository.Gets(false, x => x.LayerId == layerId).Count();
				var geomType = "Raster";

				if (!isRaster)
				{
					var sampleFeature = _featureRepository.Gets(false, x => x.LayerId == layerId && x.Geom != null).FirstOrDefault();
					if (sampleFeature?.Geom != null)
					{
						geomType = sampleFeature.Geom.GeometryType;
					}
				}

				var baseUrl = _geoserverUrl.TrimEnd('/');

				var wmsUrl = $"{baseUrl}/{_workspace}/wms?" +
							 $"service=WMS&version=1.1.1&request=GetMap" +
							 $"&layers={_workspace}:{geoLayerName}" +
							 $"&format=image/png&transparent=true";

				var tileUrl = $"/geoserver/{_workspace}/wms?" +
							  $"service=WMS&version=1.1.1&request=GetMap" +
							  $"&layers={_workspace}:{geoLayerName}" +
							  $"&format=image/png&transparent=true" +
							  $"&bbox={{bbox-epsg-3857}}&width=256&height=256&srs=EPSG:3857";

				GwcInfoDto gwcInfo = null;

				if (isRaster)
				{
					try
					{
						var coverageStoreName = $"store_{safeLayerName}_{layer.Id}";
						gwcInfo = await GetGwcInfoAsync(_workspace, coverageStoreName);
					}
					catch (Exception ex)
					{
						_logger.LogWarning($"Could not get GWC info: {ex.Message}");
					}
				}

				return new GeoserverLayerResponseDto
				{
					Id = layer.Id.ToString(),
					Name = layer.Name,
					ResourceTypeCode = isRaster ? "TRUC_GIAO" : (layer.LayerType?.ToUpper() == "POINTCLOUD" ? "PC" : "VECTOR"),
					ResourceTypeName = isRaster ? "Ảnh trực giao" : $"Lớp {geomType}",
					Size = (featureCount * 1024).ToString(),
					Status = "FINISHED",
					CreatedAt = DateTime.UtcNow,
					CreatedBy = "system",
					UpdatedAt = DateTime.UtcNow,
					UpdatedBy = "system",
					Bounds = bounds,
					Center = center,
					MinZoom = 0,
					MaxZoom = 22,
					FileName = isRaster ? $"{geoLayerName}.tif" : $"{layer.Name}.geojson",
					Description = layer.Description ?? $"Layer {layer.Name}",
					Url = wmsUrl,
					PathSegment = tileUrl,
					Proj4 = layer.Srs switch
					{
						"EPSG:4326" => "+proj=longlat +datum=WGS84 +no_defs",
						"EPSG:3857" => "+proj=merc +a=6378137 +b=6378137 +lat_ts=0 +lon_0=0 +x_0=0 +y_0=0 +k=1 +units=m +nadgrids=@null +wktext +no_defs",
						_ => "+proj=longlat +datum=WGS84 +no_defs"
					},
					GwcInfo = gwcInfo
				};
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, $"❌ Error getting layer detail for {layerId}");
				return null;
			}
		}

		// 🔥 THÊM METHOD CHUYỂN ĐỔI TỌA ĐỘ
		private async Task<double[]> GetRealBoundsFromGeoserverAsync(string workspace, string layerName)
		{
			try
			{
				var fullLayerName = $"{workspace}:{layerName}";

				// 🔥 API ĐÚNG CHO RASTER LAYER
				var response = await _httpClient.GetAsync($"{_geoserverUrl}/rest/workspaces/{workspace}/coveragestores/{layerName}/coverages/{layerName}.json");

				if (response.IsSuccessStatusCode)
				{
					var content = await response.Content.ReadAsStringAsync();
					var json = JsonDocument.Parse(content);

					_logger.LogInformation($"Coverage response: {content}");

					// Tìm nativeBoundingBox
					if (json.RootElement.TryGetProperty("coverage", out var coverage))
					{
						if (coverage.TryGetProperty("nativeBoundingBox", out var bbox))
						{
							var minx = bbox.GetProperty("minx").GetDouble();
							var miny = bbox.GetProperty("miny").GetDouble();
							var maxx = bbox.GetProperty("maxx").GetDouble();
							var maxy = bbox.GetProperty("maxy").GetDouble();

							_logger.LogInformation($"Real bounds from GeoServer: [{minx}, {miny}, {maxx}, {maxy}]");
							return new[] { minx, miny, maxx, maxy };
						}
						else if (coverage.TryGetProperty("latLonBoundingBox", out var lonLatBbox))
						{
							var minx = lonLatBbox.GetProperty("minx").GetDouble();
							var miny = lonLatBbox.GetProperty("miny").GetDouble();
							var maxx = lonLatBbox.GetProperty("maxx").GetDouble();
							var maxy = lonLatBbox.GetProperty("maxy").GetDouble();

							_logger.LogInformation($"Real bounds (lat/lon): [{minx}, {miny}, {maxx}, {maxy}]");
							return new[] { minx, miny, maxx, maxy };
						}
					}
				}

				// Fallback: thử API khác
				var fallbackResponse = await _httpClient.GetAsync($"{_geoserverUrl}/rest/layers/{fullLayerName}.json");
				if (fallbackResponse.IsSuccessStatusCode)
				{
					var content = await fallbackResponse.Content.ReadAsStringAsync();
					var json = JsonDocument.Parse(content);

					if (json.RootElement.TryGetProperty("layer", out var layerElement))
					{
						if (layerElement.TryGetProperty("resource", out var resource))
						{
							if (resource.TryGetProperty("nativeBoundingBox", out var bbox))
							{
								var minx = bbox.GetProperty("minx").GetDouble();
								var miny = bbox.GetProperty("miny").GetDouble();
								var maxx = bbox.GetProperty("maxx").GetDouble();
								var maxy = bbox.GetProperty("maxy").GetDouble();

								return new[] { minx, miny, maxx, maxy };
							}
						}
					}
				}

				_logger.LogWarning($"Cannot get real bounds for {fullLayerName}");
				return null;
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "Error getting real bounds");
				return null;
			}
		}
		private async Task<double[]> GetTileCacheBoundsAsync(string workspace, string layerName)
		{
			try
			{
				var fullLayerName = $"{workspace}:{layerName}";
				var response = await _httpClient.GetAsync($"{_geoserverUrl}/gwc/rest/layers/{fullLayerName}.json");

				if (response.IsSuccessStatusCode)
				{
					var content = await response.Content.ReadAsStringAsync();
					var json = JsonDocument.Parse(content);

					var gridSubsets = json.RootElement
						.GetProperty("GeoServerLayer")
						.GetProperty("gridSubsets");

					foreach (var subset in gridSubsets.EnumerateArray())
					{
						var gridSetName = subset.GetProperty("gridSetName").GetString();

						// Ưu tiên lấy EPSG:4326
						if (gridSetName == "EPSG:4326")
						{
							var coords = subset.GetProperty("extent").GetProperty("coords");
							var coordsList = coords.EnumerateArray().Select(c => c.GetDouble()).ToList();

							return new double[]
							{
						coordsList[0], // minx
                        coordsList[1], // miny
                        coordsList[2], // maxx
                        coordsList[3]  // maxy
							};
						}
					}
				}
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "Error getting tile cache bounds");
			}

			return null;
		}
		private async Task<double[]> GetLayerBoundsAsync(string workspace, string layerName)
		{
			try
			{
				var fullLayerName = $"{workspace}:{layerName}";

				// Bước 1: Lấy thông tin layer để biết resource href
				var response = await _httpClient.GetAsync(
					$"{_geoserverUrl}/rest/layers/{fullLayerName}.json"
				);

				if (!response.IsSuccessStatusCode)
				{
					_logger.LogError($"Failed to get layer: {response.StatusCode}");
					return null;
				}

				var content = await response.Content.ReadAsStringAsync();
				var json = JsonDocument.Parse(content);

				var layer = json.RootElement.GetProperty("layer");
				var resource = layer.GetProperty("resource");

				// Lấy href của coverage resource
				var resourceHref = resource.GetProperty("href").GetString();

				_logger.LogInformation($"Resource href: {resourceHref}");

				// Bước 2: Gọi API để lấy thông tin chi tiết của coverage
				var coverageResponse = await _httpClient.GetAsync(resourceHref);

				if (!coverageResponse.IsSuccessStatusCode)
				{
					_logger.LogError($"Failed to get coverage: {coverageResponse.StatusCode}");
					return null;
				}

				var coverageContent = await coverageResponse.Content.ReadAsStringAsync();
				var coverageJson = JsonDocument.Parse(coverageContent);

				var coverage = coverageJson.RootElement.GetProperty("coverage");

				// Lấy native bounding box từ coverage
				/*if (coverage.TryGetProperty("nativeBoundingBox", out var bbox))
				{
					var minx = bbox.GetProperty("minx").GetDouble();
					var miny = bbox.GetProperty("miny").GetDouble();
					var maxx = bbox.GetProperty("maxx").GetDouble();
					var maxy = bbox.GetProperty("maxy").GetDouble();

					_logger.LogInformation($"✅ Layer bounds (native): {minx}, {miny}, {maxx}, {maxy}");

					return new double[] { minx, miny, maxx, maxy };
				}*/

				// Fallback sang latLonBoundingBox
				if (coverage.TryGetProperty("latLonBoundingBox", out var latLonBbox))
				{
					var minx = latLonBbox.GetProperty("minx").GetDouble();
					var miny = latLonBbox.GetProperty("miny").GetDouble();
					var maxx = latLonBbox.GetProperty("maxx").GetDouble();
					var maxy = latLonBbox.GetProperty("maxy").GetDouble();

					_logger.LogInformation($"✅ Layer bounds (lat/lon): {minx}, {miny}, {maxx}, {maxy}");

					return new double[] { minx, miny, maxx, maxy };
				}

				_logger.LogWarning("No bounding box found in coverage");
				return null;
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "Error getting layer bounds");
				return null;
			}
		}
		#region Style Management for DXF/Vector

		/// <summary>
		/// Tạo style dựa trên properties từ DXF (màu sắc, layer, entity type)
		/// </summary>
		private async Task CreateStyleFromProperties(long layerId)
		{
			try
			{
				var layer = _layerRepository.Get(false, x => x.Id == layerId);
				if (layer == null) return;

				var features = _featureRepository.Gets(false, x => x.LayerId == layerId).ToList();
				if (!features.Any()) return;

				Console.WriteLine($"🎨 Creating dynamic style for layer {layer.Name}...");

				// Phân tích màu sắc từ properties
				var colorGroups = new Dictionary<string, ColorStyleInfo>();

				foreach (var feature in features)
				{
					var props = JObject.Parse(feature.Properties);

					var fillColor = props["fill_color"]?.ToString();
					var strokeColor = props["stroke_color"]?.ToString();
					var dxfLayer = props["dxf_layer"]?.ToString() ?? props["Layer"]?.ToString() ?? "0";
					var dxfEntity = props["dxf_entity"]?.ToString() ?? "Unknown";

					if (!string.IsNullOrEmpty(fillColor))
					{
						var key = fillColor;
						if (!colorGroups.ContainsKey(key))
						{
							colorGroups[key] = new ColorStyleInfo
							{
								FillColor = fillColor,
								StrokeColor = strokeColor ?? "#666666",
								LayerNames = new HashSet<string>(),
								EntityTypes = new HashSet<string>(),
								Count = 0
							};
						}

						colorGroups[key].LayerNames.Add(dxfLayer);
						colorGroups[key].EntityTypes.Add(dxfEntity);
						colorGroups[key].Count++;
					}
				}

				// Tạo SLD style
				var styleName = $"{layer.Name}_style";
				var sldBuilder = new StringBuilder();

				sldBuilder.AppendLine(@"<?xml version=""1.0"" encoding=""UTF-8""?>");
				sldBuilder.AppendLine(@"<StyledLayerDescriptor version=""1.0.0"" xmlns=""http://www.opengis.net/sld""");
				sldBuilder.AppendLine(@"  xmlns:ogc=""http://www.opengis.net/ogc"">");
				sldBuilder.AppendLine(@"  <NamedLayer>");
				sldBuilder.AppendLine($@"    <Name>{styleName}</Name>");
				sldBuilder.AppendLine(@"    <UserStyle>");
				sldBuilder.AppendLine(@"      <Title>DXF Style</Title>");
				sldBuilder.AppendLine(@"      <FeatureTypeStyle>");

				// Rules cho từng nhóm màu
				foreach (var colorGroup in colorGroups.OrderByDescending(x => x.Value.Count))
				{
					var color = colorGroup.Value;

					// Rule cho LineString (từ DXF)
					sldBuilder.AppendLine($@"
        <Rule>
          <Title>Line - {color.FillColor}</Title>
          <Filter>
            <PropertyIsEqualTo>
              <PropertyName>fill_color</PropertyName>
              <Literal>{color.FillColor}</Literal>
            </PropertyIsEqualTo>
          </Filter>
          <LineSymbolizer>
            <Stroke>
              <CssParameter name=""stroke"">{color.StrokeColor}</CssParameter>
              <CssParameter name=""stroke-width"">2</CssParameter>
            </Stroke>
          </LineSymbolizer>
        </Rule>");

					// Rule cho Polygon nếu có
					sldBuilder.AppendLine($@"
        <Rule>
          <Title>Polygon - {color.FillColor}</Title>
          <Filter>
            <PropertyIsEqualTo>
              <PropertyName>fill_color</PropertyName>
              <Literal>{color.FillColor}</Literal>
            </PropertyIsEqualTo>
          </Filter>
          <PolygonSymbolizer>
            <Fill>
              <CssParameter name=""fill"">{color.FillColor}</CssParameter>
              <CssParameter name=""fill-opacity"">0.6</CssParameter>
            </Fill>
            <Stroke>
              <CssParameter name=""stroke"">{color.StrokeColor}</CssParameter>
              <CssParameter name=""stroke-width"">1</CssParameter>
            </Stroke>
          </PolygonSymbolizer>
        </Rule>");
				}

				// Rule mặc định
				sldBuilder.AppendLine(@"
        <Rule>
          <Title>Default Style</Title>
          <LineSymbolizer>
            <Stroke>
              <CssParameter name=""stroke"">#0000FF</CssParameter>
              <CssParameter name=""stroke-width"">2</CssParameter>
            </Stroke>
          </LineSymbolizer>
          <PolygonSymbolizer>
            <Fill>
              <CssParameter name=""fill"">#CCCCCC</CssParameter>
              <CssParameter name=""fill-opacity"">0.5</CssParameter>
            </Fill>
            <Stroke>
              <CssParameter name=""stroke"">#666666</CssParameter>
              <CssParameter name=""stroke-width"">1</CssParameter>
            </Stroke>
          </PolygonSymbolizer>
        </Rule>
      </FeatureTypeStyle>
    </UserStyle>
  </NamedLayer>
</StyledLayerDescriptor>");

				var sldContent = sldBuilder.ToString();

				// Upload style lên GeoServer
				var styleExists = await CheckStyleExistsAsync(styleName);

				if (!styleExists)
				{
					var content = new StringContent(sldContent, Encoding.UTF8, "application/vnd.ogc.sld+xml");
					var response = await _httpClient.PostAsync($"{_geoserverUrl}/rest/styles?name={styleName}", content);

					if (response.IsSuccessStatusCode)
					{
						Console.WriteLine($"   ✅ Style created: {styleName}");
						await SetLayerStyleAsync(_workspace, layer.Name, styleName);
					}
					else
					{
						var error = await response.Content.ReadAsStringAsync();
						Console.WriteLine($"   ⚠️ Failed to create style: {error}");
					}
				}
				else
				{
					Console.WriteLine($"   ℹ️ Style already exists: {styleName}");
					await SetLayerStyleAsync(_workspace, layer.Name, styleName);
				}
			}
			catch (Exception ex)
			{
				Console.WriteLine($"   ❌ Error creating style: {ex.Message}");
				_logger.LogError(ex, "Error creating style from properties");
			}
		}

		/// <summary>
		/// Tạo style đơn giản cho vector layer
		/// </summary>


		/// <summary>
		/// Helper methods cho style
		/// </summary>

		private class ColorStyleInfo
		{
			public string FillColor { get; set; }
			public string StrokeColor { get; set; }
			public HashSet<string> EntityTypes { get; set; } = new HashSet<string>();
			public HashSet<string> LayerNames { get; set; } = new HashSet<string>();
			public int Count { get; set; }
		}

		#endregion
		public async Task<bool> CheckStyleExistsAsync(string styleName)
		{
			try
			{
				var response = await _httpClient.GetAsync($"{_geoserverUrl}/rest/styles/{styleName}.json");
				return response.IsSuccessStatusCode;
			}
			catch
			{
				return false;
			}
		}

		public async Task<bool> SetLayerStyleAsync(string workspace, string layerName, string styleName)
		{
			try
			{
				var payload = new
				{
					layer = new
					{
						defaultStyle = new { name = styleName }
					}
				};

				var json = JsonSerializer.Serialize(payload);
				var content = new StringContent(json, Encoding.UTF8, "application/json");

				var response = await _httpClient.PutAsync(
					$"{_geoserverUrl}/rest/layers/{workspace}:{layerName}",
					content);

				return response.IsSuccessStatusCode;
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "Error setting layer style");
				return false;
			}
		}
		// Đảm bảo method PublishVectorLayerAsync đã hoạt động tốt
		// Method này sẽ publish layer từ PostGIS datastore

/*		public async Task<bool> PublishVectorLayerAsync(long layerId)
		{
			try
			{
				var layer = _layerRepository.Get(false, x => x.Id == layerId);
				if (layer == null) return false;

				var envReady = await EnsureWorkspaceAndDatastoreAsync();
				if (!envReady) return false;

				var features = _featureRepository.Gets(false, x => x.LayerId == layerId).ToList();
				if (!features.Any()) return false;

				var sampleFeature = features.FirstOrDefault(f => f.Geom != null);
				string geomType = sampleFeature?.Geom?.GeometryType ?? "LineString";

				// ======================
				// QUAN TRỌNG: Xác định đúng SRID từ bounds
				// ======================
				int nativeSrid = sampleFeature?.Geom?.SRID ?? 0;
				var bounds = await GetLayerBoundsAsync(layerId);

				// Nếu SRID = 0 hoặc bounds là tọa độ VN-2000 (khoảng 500000-700000, 2000000-2500000)
				if (nativeSrid == 0 || (bounds[0] > 500000 && bounds[0] < 700000 && bounds[1] > 2000000 && bounds[1] < 2500000))
				{
					// VN-2000 zone 5 (kinh tuyến trung ương 105°)
					nativeSrid = 3405;
					_logger.LogInformation($"Detected VN-2000 coordinates, using EPSG:{nativeSrid}");

					// Cập nhật SRID cho geometry trong database
					await UpdateGeometrySrid(layerId, nativeSrid);
				}

				// Tính bounds chuyển đổi sang WGS84 để hiển thị đúng
				var wgs84Bounds = await ConvertBoundsToWgs84(bounds, nativeSrid);

				_logger.LogInformation($"Native SRID: EPSG:{nativeSrid}");
				_logger.LogInformation($"Native bounds: [{bounds[0]}, {bounds[1]}, {bounds[2]}, {bounds[3]}]");
				_logger.LogInformation($"WGS84 bounds: [{wgs84Bounds.minx}, {wgs84Bounds.miny}, {wgs84Bounds.maxx}, {wgs84Bounds.maxy}]");

				// Tạo feature type với SRS đúng
				var featureType = new
				{
					featureType = new
					{
						name = layer.Name,
						nativeName = "features",  // Tên bảng trong PostGIS
						title = layer.Name,
						@abstract = layer.Description ?? $"Layer from DXF: {layer.Name}",
						srs = $"EPSG:{nativeSrid}",  // Native SRS là VN-2000
						nativeBoundingBox = new
						{
							minx = bounds[0],
							miny = bounds[1],
							maxx = bounds[2],
							maxy = bounds[3],
							crs = $"EPSG:{nativeSrid}"
						},
						latLonBoundingBox = new
						{
							minx = wgs84Bounds.minx,
							miny = wgs84Bounds.miny,
							maxx = wgs84Bounds.maxx,
							maxy = wgs84Bounds.maxy,
							crs = "EPSG:4326"  // WGS84 cho hiển thị
						},
						enabled = true
					}
				};

				var jsonRequest = JsonSerializer.Serialize(featureType, new JsonSerializerOptions
				{
					WriteIndented = true,
					PropertyNamingPolicy = JsonNamingPolicy.CamelCase
				});

				_logger.LogInformation($"Publishing layer with config: {jsonRequest}");

				var content = new StringContent(jsonRequest, Encoding.UTF8, "application/json");

				// Xóa layer cũ nếu tồn tại
				var layerExists = await CheckLayerExistsAsync(layer.Name);
				if (layerExists)
				{
					_logger.LogInformation($"Deleting existing layer: {layer.Name}");
					await _httpClient.DeleteAsync(
						$"{_geoserverUrl}/rest/workspaces/{_workspace}/datastores/{_datastore}/featuretypes/{layer.Name}");
					await Task.Delay(1000);
				}

				var response = await _httpClient.PostAsync(
					$"{_geoserverUrl}/rest/workspaces/{_workspace}/datastores/{_datastore}/featuretypes",
					content);

				if (response.IsSuccessStatusCode)
				{
					_logger.LogInformation($"✅ Layer {layer.Name} published successfully");

					// Tạo style
					await CreateStyleFromProperties(layer.Id);

					// Cập nhật lại bounds trong GeoServer để chắc chắn
					await RecalculateLayerBounds(layer.Name, bounds, wgs84Bounds, nativeSrid);

					return true;
				}

				var error = await response.Content.ReadAsStringAsync();
				_logger.LogError($"❌ Failed to publish layer: {error}");
				return false;
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, $"Error publishing vector layer {layerId}");
				return false;
			}
		}*/

		/// <summary>
		/// Tính lại bounds sau khi publish
		/// </summary>
		public async Task<bool> PublishVectorLayerAsync(long layerId)
		{
			try
			{
				// Kiểm tra workspace và datastore trước
				var envReady = await EnsureWorkspaceAndDatastoreAsync();
				if (!envReady)
				{
					_logger.LogError("GeoServer environment not ready");
					return false;
				}

				var layer = _layerRepository.Get(false, x => x.Id == layerId);
				if (layer == null)
				{
					_logger.LogError($"Layer {layerId} not found in database");
					return false;
				}

				// Kiểm tra dữ liệu
				var features = _featureRepository.Gets(false, x => x.LayerId == layerId).ToList();
				if (!features.Any())
				{
					_logger.LogWarning($"Layer {layer.Name} has no features. Cannot publish empty layer.");
					return false;
				}

				// Xác định geometry type và SRID từ dữ liệu thực tế
				var sampleFeature = features.FirstOrDefault(f => f.Geom != null);
				string geomType = "Geometry";
				int nativeSrid = 4326;
				double[] bounds;

				if (sampleFeature?.Geom != null)
				{
					geomType = sampleFeature.Geom.GeometryType;
					nativeSrid = sampleFeature.Geom.SRID == 0 ? 3405 : sampleFeature.Geom.SRID; // Mặc định là VN-2000

					// Kiểm tra nếu là tọa độ VN-2000
					bounds = await GetLayerBoundsAsync(layerId);
					if (bounds[0] > 500000 && bounds[0] < 700000 && bounds[1] > 2000000 && bounds[1] < 2500000)
					{
						nativeSrid = 3405; // VN-2000 zone 5
						_logger.LogInformation($"Detected VN-2000 coordinates, using EPSG:{nativeSrid}");
					}
				}
				else
				{
					bounds = await GetLayerBoundsAsync(layerId);
				}

				var geoserverLayerName = layer.Name ?? $"layer_{layerId}";

				// Tính WGS84 bounds từ VN-2000 bounds
				var wgs84Bounds = ConvertToWgs84Bounds(bounds, nativeSrid);

				// SỬA SQL: KHÔNG bao gồm cột id để tránh lỗi CQL
				var sql = $@"
            SELECT 
                f.properties::text as properties,
                f.geom::geometry as geom
            FROM features f
            WHERE f.layer_id = {layerId}";

				var featureType = new
				{
					featureType = new
					{
						name = geoserverLayerName,
						nativeName = "features",
						title = layer.Name,
						@abstract = layer.Description ?? "",
						srs = $"EPSG:{nativeSrid}",
						nativeBoundingBox = new
						{
							minx = bounds[0],
							miny = bounds[1],
							maxx = bounds[2],
							maxy = bounds[3],
							crs = $"EPSG:{nativeSrid}"
						},
						latLonBoundingBox = new
						{
							minx = wgs84Bounds.minx,
							miny = wgs84Bounds.miny,
							maxx = wgs84Bounds.maxx,
							maxy = wgs84Bounds.maxy,
							crs = "EPSG:4326"
						},
						enabled = true,
						metadata = new
						{
							entry = new[]
							{
						new
						{
							key = "JDBC_VIRTUAL_TABLE",
							virtualTable = new
							{
								name = geoserverLayerName,
								sql = sql,
								escapeSql = false,
								geometry = new
								{
									name = "geom",
									type = geomType,
									srid = nativeSrid
								},
								parameters = new object[0]
							}
						}
					}
						}
					}
				};

				// Log request để debug
				var jsonRequest = JsonSerializer.Serialize(featureType, new JsonSerializerOptions { WriteIndented = true });
				_logger.LogInformation($"Publishing layer with config: {jsonRequest}");

				var content = new StringContent(JsonSerializer.Serialize(featureType), Encoding.UTF8, "application/json");

				// Xóa layer cũ nếu tồn tại để tránh conflict
				var layerExists = await CheckLayerExistsAsync(geoserverLayerName);
				if (layerExists)
				{
					_logger.LogInformation($"Layer {geoserverLayerName} already exists. Deleting and recreating...");
					await _httpClient.DeleteAsync(
						$"{_geoserverUrl}/rest/workspaces/{_workspace}/datastores/{_datastore}/featuretypes/{geoserverLayerName}");
					await Task.Delay(1000);
				}

				// Tạo layer mới
				_logger.LogInformation($"Creating new layer {geoserverLayerName}...");
				var response = await _httpClient.PostAsync(
					$"{_geoserverUrl}/rest/workspaces/{_workspace}/datastores/{_datastore}/featuretypes",
					content);

				if (response.IsSuccessStatusCode)
				{
					// Refresh layer cache trong GeoServer
					await ReloadLayerAsync(geoserverLayerName);

					// Gán style phù hợp với màu sắc từ DXF
					await CreateStyleFromProperties(layerId);

					_logger.LogInformation($"Layer {geoserverLayerName} published/updated successfully");
					return true;
				}

				var errorBody = await response.Content.ReadAsStringAsync();
				_logger.LogError($"Publish failed: {response.StatusCode} - {errorBody}");
				return false;
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, $"Error publishing layer {layerId}");
				return false;
			}
		}

		// Hàm chuyển đổi bounds từ VN-2000 sang WGS84
		/*private (double minx, double miny, double maxx, double maxy) ConvertToWgs84Bounds(double[] vn2000Bounds, int srid)
		{
			try
			{
				// Nếu đã là WGS84 thì trả về nguyên
				if (srid == 4326)
				{
					return (vn2000Bounds[0], vn2000Bounds[1], vn2000Bounds[2], vn2000Bounds[3]);
				}

				// Chuyển đổi từ VN-2000 sang WGS84 (công thức gần đúng)
				// VN-2000 zone 5: kinh tuyến trung ương 105°
				double centerY = (vn2000Bounds[1] + vn2000Bounds[3]) / 2;
				double centerLat = centerY / 111319.9;
				double cosLat = Math.Cos(centerLat * Math.PI / 180);

				double minLng = 105 + (vn2000Bounds[0] - 500000) / (111319.9 * cosLat);
				double maxLng = 105 + (vn2000Bounds[2] - 500000) / (111319.9 * cosLat);
				double minLat = vn2000Bounds[1] / 111319.9;
				double maxLat = vn2000Bounds[3] / 111319.9;

				_logger.LogInformation($"Converted bounds: VN-2000 -> WGS84: ({minLng}, {minLat}) to ({maxLng}, {maxLat})");

				return (Math.Min(minLng, maxLng), Math.Min(minLat, maxLat), Math.Max(minLng, maxLng), Math.Max(minLat, maxLat));
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "Error converting bounds");
				return (vn2000Bounds[0], vn2000Bounds[1], vn2000Bounds[2], vn2000Bounds[3]);
			}
		}*/

		/// <summary>
		/// Publish vector layer với SRID xác định (cho DXF VN-2000)
		/// </summary>
		public async Task<bool> PublishVectorLayerWithSridAsync(long layerId, int srid = 3405)
		{
			try
			{
				var envReady = await EnsureWorkspaceAndDatastoreAsync();
				if (!envReady)
				{
					_logger.LogError("GeoServer environment not ready");
					return false;
				}

				var layer = _layerRepository.Get(false, x => x.Id == layerId);
				if (layer == null)
				{
					_logger.LogError($"Layer {layerId} not found in database");
					return false;
				}

				var features = _featureRepository.Gets(false, x => x.LayerId == layerId).ToList();
				if (!features.Any())
				{
					_logger.LogWarning($"Layer {layer.Name} has no features");
					return false;
				}

				var sampleFeature = features.FirstOrDefault(f => f.Geom != null);
				string geomType = "Geometry";

				if (sampleFeature?.Geom != null)
				{
					geomType = sampleFeature.Geom.GeometryType;
					// 🔥 LẤY SRID THỰC TẾ TỪ GEOMETRY
					/*if (sampleFeature.Geom.SRID != 0)
					{
						srid = sampleFeature.Geom.SRID;
					}*/
				}

				// Tính bounds từ dữ liệu
				var bounds = await GetLayerBoundsAsync(layerId);

				// 🔥 QUAN TRỌNG: Chuyển đổi bounds sang WGS84 để hiển thị đúng trên bản đồ
				var wgs84Bounds = ConvertToWgs84Bounds(bounds, srid);
				var store = "store_"+layer.Name+"_"+layerId;
				var geoserverLayerName = store ?? $"layer_{layerId}";

				_logger.LogInformation($"Publishing layer with native SRID=EPSG:{srid}");
				_logger.LogInformation($"Native bounds: [{bounds[0]}, {bounds[1]}, {bounds[2]}, {bounds[3]}]");
				_logger.LogInformation($"WGS84 bounds: [{wgs84Bounds.minx}, {wgs84Bounds.miny}, {wgs84Bounds.maxx}, {wgs84Bounds.maxy}]");

				// SQL query để lấy dữ liệu
				var sql = $@"
            SELECT 
                f.properties::text as properties,
                f.geom::geometry as geom
            FROM features f
            WHERE f.layer_id = {layerId}";

				var featureType = new
				{
					featureType = new
					{
						name = geoserverLayerName,
						nativeName = "features",
						title = layer.Name,
						@abstract = layer.Description ?? "",
						srs = $"EPSG:{srid}",
						nativeBoundingBox = new
						{
							minx = bounds[0],
							miny = bounds[1],
							maxx = bounds[2],
							maxy = bounds[3],
							crs = $"EPSG:{srid}"
						},
						latLonBoundingBox = new
						{
							minx = wgs84Bounds.minx,
							miny = wgs84Bounds.miny,
							maxx = wgs84Bounds.maxx,
							maxy = wgs84Bounds.maxy,
							crs = "EPSG:4326"
						},
						enabled = true,
						metadata = new
						{
							entry = new[]
							{
						new
						{
							key = "JDBC_VIRTUAL_TABLE",
							virtualTable = new
							{
								name = geoserverLayerName,
								sql = sql,
								escapeSql = false,
								geometry = new
								{
									name = "geom",
									type = geomType,
									srid = srid
								},
								parameters = new object[0]
							}
						}
					}
						}
					}
				};

				var jsonRequest = JsonSerializer.Serialize(featureType, new JsonSerializerOptions { WriteIndented = true });
				_logger.LogInformation($"Publishing config: {jsonRequest}");

				var content = new StringContent(jsonRequest, Encoding.UTF8, "application/json");

				// Xóa layer cũ nếu tồn tại
				var layerExists = await CheckLayerExistsAsync(geoserverLayerName);
				if (layerExists)
				{
					_logger.LogInformation($"Deleting existing layer: {geoserverLayerName}");
					await _httpClient.DeleteAsync(
						$"{_geoserverUrl}/rest/workspaces/{_workspace}/datastores/{_datastore}/featuretypes/{geoserverLayerName}");
					await Task.Delay(1000);
				}

				var response = await _httpClient.PostAsync(
					$"{_geoserverUrl}/rest/workspaces/{_workspace}/datastores/{_datastore}/featuretypes",
					content);

				if (response.IsSuccessStatusCode)
				{
					await ReloadLayerAsync(geoserverLayerName);

					// Tạo style phù hợp
					await CreateStyleFromProperties(layerId);

					// Cập nhật layer.Srs
					layer.Srs = $"EPSG:{srid}";
					_layerRepository.Update(layer);
					await _context.SaveChangesAsync();

					_logger.LogInformation($"✅ Layer {geoserverLayerName} published with EPSG:{srid}");
					return true;
				}

				var errorBody = await response.Content.ReadAsStringAsync();
				_logger.LogError($"Publish failed: {response.StatusCode} - {errorBody}");
				return false;
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, $"Error publishing layer {layerId}");
				return false;
			}
		}

		/// <summary>
		/// Chuyển đổi bounds từ VN-2000 sang WGS84
		/// </summary>
		private (double minx, double miny, double maxx, double maxy) ConvertToWgs84Bounds(double[] vn2000Bounds, int srid)
		{
			try
			{
				// Nếu đã là WGS84 thì trả về nguyên
				if (srid == 4326)
				{
					return (vn2000Bounds[0], vn2000Bounds[1], vn2000Bounds[2], vn2000Bounds[3]);
				}

				// Công thức chuyển đổi từ VN-2000 zone 5 (kinh tuyến trung ương 105°)
				// Công thức gần đúng: 
				// Kinh độ = 105 + (x - 500000) / (111319.9 * cos(vĩ độ trung bình))
				// Vĩ độ = y / 111319.9

				double centerY = (vn2000Bounds[1] + vn2000Bounds[3]) / 2;
				double centerLat = centerY / 111319.9;
				double cosLat = Math.Cos(centerLat * Math.PI / 180);

				// Đảm bảo cosLat không quá nhỏ
				cosLat = Math.Max(cosLat, 0.5);

				double minLng = 105 + (vn2000Bounds[0] - 500000) / (111319.9 * cosLat);
				double maxLng = 105 + (vn2000Bounds[2] - 500000) / (111319.9 * cosLat);
				double minLat = vn2000Bounds[1] / 111319.9;
				double maxLat = vn2000Bounds[3] / 111319.9;

				_logger.LogInformation($"Converted bounds: VN-2000({srid}) -> WGS84: ({minLng}, {minLat}) to ({maxLng}, {maxLat})");

				return (Math.Min(minLng, maxLng), Math.Min(minLat, maxLat), Math.Max(minLng, maxLng), Math.Max(minLat, maxLat));
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "Error converting bounds");
				return (vn2000Bounds[0], vn2000Bounds[1], vn2000Bounds[2], vn2000Bounds[3]);
			}
		}
	}
}