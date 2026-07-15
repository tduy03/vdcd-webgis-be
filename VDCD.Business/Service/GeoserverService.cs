using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using ProjNet.CoordinateSystems;
using ProjNet.CoordinateSystems.Transformations;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using VDCD.Business.Helper;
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

		#region Helper Methods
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
	<mimeFormats>
        <string>image/png</string>
        <string>image/jpeg</string>
        <string>image/png8</string>
    </mimeFormats>
    <gridSubsets>
        <gridSubset>
            <gridSetName>EPSG:4326</gridSetName>
            <extent>
                <coords>
                    <double>{realBounds[0].ToString(CultureInfo.InvariantCulture)}</double>
                    <double>{realBounds[1].ToString(CultureInfo.InvariantCulture)}</double>
                    <double>{realBounds[2].ToString(CultureInfo.InvariantCulture)}</double>
                    <double>{realBounds[3].ToString(CultureInfo.InvariantCulture)}</double>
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
				LogHelper.LogError(ex);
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
				layer.Status = "PUBLISHED";
				_layerRepository.Update(layer);
				await _context.SaveChangesAsync();

				_logger.LogInformation($"✅ Raster published with GWC cache: {layer.Name}");
				return true;
			}
			catch (Exception ex)
			{
				LogHelper.LogError(ex);
				_logger.LogError(ex, "❌ Error publishing raster with GWC");
				return false;
			}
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
				LogHelper.LogError(ex);
				return new GwcInfoDto
				{
					Enabled = false,
					Message = $"Không thể lấy thông tin GWC: {ex.Message}"
				};
			}
		}


		// CẬP NHẬT GeoserverLayerResponseDto (nếu chưa có)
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
					layer.Status = "CACHED";
					_layerRepository.Update(layer);
					await _context.SaveChangesAsync();
					_logger.LogInformation($"✅ Seed cache started for {fullLayerName} with {selectedGridSet}");
					return true;
				}
				layer.Status = "Faild Cache";
				_layerRepository.Update(layer);
				await _context.SaveChangesAsync();
				// 6. Nếu thất bại, thử gridSet còn lại
				var fallbackGridSet = selectedGridSet == "EPSG:4326" ? "EPSG:900913" : "EPSG:4326";
				_logger.LogInformation($"Trying fallback grid set: {fallbackGridSet}");

				return await SeedWithGridSet(fullLayerName, fallbackGridSet, minZoom, maxZoom);
			}
			catch (Exception ex)
			{
				LogHelper.LogError(ex);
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
					LayerType = layer.LayerType,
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
				LogHelper.LogError(ex);
				_logger.LogError(ex, $"❌ Error getting layer detail for {layerId}");
				return null;
			}
		}

		// 🔥 THÊM METHOD CHUYỂN ĐỔI TỌA ĐỘ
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
				LogHelper.LogError(ex);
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
					layer.Status = "PUBLISHED";
					_layerRepository.Update(layer);
					await _context.SaveChangesAsync();

					_logger.LogInformation($"✅ Layer {geoserverLayerName} published with EPSG:{srid}");
					return true;
				}
				layer.Status = "FAILED";
				_layerRepository.Update(layer);
				await _context.SaveChangesAsync();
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
		/// <summary>
		/// Lấy thông tin layer DXF từ GeoServer bao gồm URL GeoJSON và hỗ trợ chuyển đổi sang WGS84
		/// </summary>
		public async Task<DxfLayerGeoJsonDto> GetDxfLayerGeoJsonAsync(long layerId, bool convertToWgs84 = true)
		{
			try
			{
				// Lấy layer từ database
				var layer = _layerRepository.Get(false, x => x.Id == layerId);
				if (layer == null)
				{
					_logger.LogWarning($"Layer {layerId} not found");
					return null;
				}
				// Lấy tên layer trong GeoServer
				string geoserverLayerName = layer.Name;
				var storelayername = $"store_{geoserverLayerName}_{layerId}";

				// Kiểm tra xem layer đã được publish chưa
				var layerExists = await CheckLayerExistsAsync(storelayername);
				if (!layerExists)
				{
					_logger.LogWarning($"Layer {geoserverLayerName} not published in GeoServer");
					return null;
				}

				// Xây dựng URL GeoServer
				var baseUrl = _geoserverUrl.TrimEnd('/');

				// ======================
				// Lấy bounds TRỰC TIẾP từ GeoServer
				// ======================
				double[] originalBounds = null;
				double[] wgs84Bounds = null;

				try
				{
					// Gọi REST API để lấy thông tin feature type
					var featureTypeUrl = $"{baseUrl}/rest/workspaces/{_workspace}/datastores/{_datastore}/featuretypes/{storelayername}.json";
					var response = await _httpClient.GetAsync(featureTypeUrl);

					if (response.IsSuccessStatusCode)
					{
						var content = await response.Content.ReadAsStringAsync();
						var json = JsonDocument.Parse(content);

						var featureType = json.RootElement.GetProperty("featureType");
						if (featureType.TryGetProperty("latLonBoundingBox", out var latLonBbox))
						{
							var minx = latLonBbox.GetProperty("minx").GetDouble();
							var miny = latLonBbox.GetProperty("miny").GetDouble();
							var maxx = latLonBbox.GetProperty("maxx").GetDouble();
							var maxy = latLonBbox.GetProperty("maxy").GetDouble();

							// Kiểm tra xem có phải là tọa độ VN-2000 không (giá trị lớn)
							// Nếu minx > 100000 và maxx < 1000000 thì khả năng là VN-2000
							bool isVn2000 = minx > 100000 && minx < 1000000 && maxx > 100000 && maxx < 1000000;

							if (isVn2000)
							{
								_logger.LogInformation($"latLonBoundingBox is actually VN-2000, converting to WGS84...");

								// Chuyển đổi từ VN-2000 sang WGS84
								var minWgs84 = ConvertVn2000ToWgs84(minx, miny);
								var maxWgs84 = ConvertVn2000ToWgs84(maxx, maxy);

								wgs84Bounds = new double[]
								{
							Math.Min(minWgs84.lng, maxWgs84.lng),
							Math.Min(minWgs84.lat, maxWgs84.lat),
							Math.Max(minWgs84.lng, maxWgs84.lng),
							Math.Max(minWgs84.lat, maxWgs84.lat)
								};
							}
							else
							{
								// Đã là WGS84
								wgs84Bounds = new double[] { minx, miny, maxx, maxy };
							}

							_logger.LogInformation($"WGS84 bounds: [{string.Join(", ", wgs84Bounds)}]");
						}
						// Lấy native bounding box (hệ tọa độ gốc)
						if (featureType.TryGetProperty("nativeBoundingBox", out var nativeBbox))
						{
							originalBounds = new double[]
							{
						nativeBbox.GetProperty("minx").GetDouble(),
						nativeBbox.GetProperty("miny").GetDouble(),
						nativeBbox.GetProperty("maxx").GetDouble(),
						nativeBbox.GetProperty("maxy").GetDouble()
							};
							_logger.LogInformation($"Native bounds from GeoServer: [{string.Join(", ", originalBounds)}]");
						}

						// Lấy lat/lon bounding box (WGS84)
					}
					else
					{
						_logger.LogWarning($"Failed to get bounds from GeoServer: {response.StatusCode}");
					}
				}
				catch (Exception ex)
				{
					_logger.LogError(ex, "Error getting bounds from GeoServer");
				}
				
				// ======================
				// URL cho dữ liệu gốc (VN-2000 / EPSG:3405)
				// ======================
				var originalGeoJsonUrl = $"{baseUrl}/{_workspace}/ows?" +
										 $"service=WFS&version=2.0.0&request=GetFeature" +
										 $"&typeName={_workspace}:{storelayername}" +
										 $"&outputFormat=application/json";

				var originalGeoJsonDownloadUrl = $"{baseUrl}/{_workspace}/wfs?" +
												$"service=WFS&version=2.0.0&request=GetFeature" +
												$"&typeName={_workspace}:{storelayername}" +
												$"&outputFormat=application/json" +
												$"&filename={layer.Name}.geojson";
				var wmsTemplateUrl = $"{baseUrl}/{_workspace}/wms?" +
					 $"service=WMS&version=1.1.0&request=GetMap" +
					 $"&layers={_workspace}:{storelayername}" +
					 $"&format=image/png&transparent=true" +
					 $"&srs=EPSG:5897" +
					 $"&width={{width}}&height={{height}}&bbox={{bbox}}";
				// ======================
				// URL cho dữ liệu đã chuyển sang WGS84 (EPSG:4326)
				// ======================
				string wgs84GeoJsonUrl = null;
				string wgs84GeoJsonDownloadUrl = null;

				if (convertToWgs84)
				{
					// Sử dụng WFS với tham số SRSNAME để chuyển đổi sang WGS84
					wgs84GeoJsonUrl = $"{baseUrl}/{_workspace}/ows?" +
									 $"service=WFS&version=2.0.0&request=GetFeature" +
									 $"&typeName={_workspace}:{storelayername}" +
									 $"&outputFormat=application/json" +
									 $"&srsName=EPSG:4326";

					wgs84GeoJsonDownloadUrl = $"{baseUrl}/{_workspace}/wfs?" +
											 $"service=WFS&version=2.0.0&request=GetFeature" +
											 $"&typeName={_workspace}:{storelayername}" +
											 $"&outputFormat=application/json" +
											 $"&srsName=EPSG:4326" +
											 $"&filename={layer.Name}_wgs84.geojson";
				}

				// ======================
				// URL WFS với các tham số tùy chọn khác
				// ======================
				var geoJsonWithLimitUrl = $"{baseUrl}/{_workspace}/ows?" +
										 $"service=WFS&version=2.0.0&request=GetFeature" +
										 $"&typeName={_workspace}:{storelayername}" +
										 $"&outputFormat=application/json" +
										 $"&count=1000";

				var geoJsonWithBboxUrl = $"{baseUrl}/{_workspace}/ows?" +
										$"service=WFS&version=2.0.0&request=GetFeature" +
										$"&typeName={_workspace}:{storelayername}" +
										$"&outputFormat=application/json" +
										$"&bbox={{bbox}}";

				// Đếm số lượng features
				int featureCount = _featureRepository.Gets(false, x => x.LayerId == layerId).Count();

				// Tính center từ bounds
				double[] center = null;
				if (wgs84Bounds != null && wgs84Bounds.Length == 4)
				{
					center = new double[]
					{
				(wgs84Bounds[0] + wgs84Bounds[2]) / 2,
				(wgs84Bounds[1] + wgs84Bounds[3]) / 2
					};
				}

				return new DxfLayerGeoJsonDto
				{
					Id = layer.Id,
					Name = layer.Name,
					Description = layer.Description,
					LayerType = layer.LayerType,
					// URL GeoJSON gốc (VN-2000)
					GeoJsonUrl = originalGeoJsonUrl,
					GeoJsonDownloadUrl = originalGeoJsonDownloadUrl,

					// URL GeoJSON đã chuyển sang WGS84
					GeoJsonWgs84Url = wgs84GeoJsonUrl,
					GeoJsonWgs84DownloadUrl = wgs84GeoJsonDownloadUrl,
					
					// URL khác
					WmsUrl = $"{baseUrl}/{_workspace}/wms?service=WMS&version=1.1.0&request=GetMap&layers={_workspace}:{geoserverLayerName}&format=image/png&transparent=true&srs=EPSG%3A5897",
					WfsUrl = $"{baseUrl}/{_workspace}/ows?service=WFS&version=2.0.0&request=GetFeature&typeName={_workspace}:{geoserverLayerName}",
					RestApiUrl = $"{baseUrl}/rest/workspaces/{_workspace}/datastores/{_datastore}/featuretypes/{geoserverLayerName}.json",
					WmsTemplateUrl = wmsTemplateUrl,
					// URL với các tham số tùy chọn
					GeoJsonWithLimitUrl = geoJsonWithLimitUrl,
					GeoJsonWithBboxUrl = geoJsonWithBboxUrl,

					// Thông tin layer
					Workspace = _workspace,
					Datastore = _datastore,
					GeoserverLayerName = geoserverLayerName,
					FeatureCount = featureCount,
					OriginalSrs = layer.Srs ?? "EPSG:3405",
					Wgs84Srs = "EPSG:4326",
					GeomType = layer.GeomType,

					// Bounds từ GeoServer
					OriginalBounds = originalBounds,
					Wgs84Bounds = wgs84Bounds,
					Center = center,

					// Metadata
					Published = true,
					LastUpdated = DateTime.UtcNow,

					// Thông tin convert
					ConvertSupported = true,
					ConvertNote = convertToWgs84 ? "Đã hỗ trợ chuyển đổi từ VN-2000 sang WGS84" : "Không chuyển đổi, giữ nguyên hệ tọa độ gốc"
				};
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, $"Error getting GeoJSON info for layer {layerId}");
				return null;
			}
		}
		/// <summary>
		/// Chuyển đổi tọa độ từ VN-2000 (EPSG:3405) sang WGS84 (EPSG:4326)
		/// Sử dụng công thức gần đúng cho khu vực Việt Nam
		/// </summary>
		private (double lng, double lat) ConvertVn2000ToWgs84(double x, double y)
		{
			try
			{
				// Công thức chuyển đổi gần đúng từ VN-2000 zone 5 (kinh tuyến trung ương 105°)
				// Đây là công thức đơn giản hóa, trong thực tế nên dùng thư viện ProjNet hoặc GDAL

				// Giá trị x trung bình (500000 là giá trị offset của UTM)
				double centerX = 500000;

				// Tính vĩ độ từ y (y gần bằng khoảng cách theo mét từ xích đạo)
				// 1 độ vĩ ≈ 111319.9 mét
				double lat = y / 111319.9;

				// Tính kinh độ dựa trên x
				double cosLat = Math.Cos(lat * Math.PI / 180);
				double lng = 105 + (x - centerX) / (111319.9 * cosLat);

				// Giới hạn giá trị trong phạm vi hợp lý
				lng = Math.Max(-180, Math.Min(180, lng));
				lat = Math.Max(-90, Math.Min(90, lat));

				return (lng, lat);
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, $"Error converting coordinates: x={x}, y={y}");
				// Fallback: chia tỷ lệ đơn giản
				return (x / 100000, y / 100000);
			}
		}

		/// <summary>
		/// Lấy bounds của layer từ GeoServer
		/// </summary>
		public async Task<LayerBoundsDto> GetLayerBoundsFromGeoserverAsync(long layerId)
		{
			try
			{
				var layer = _layerRepository.Get(false, x => x.Id == layerId);
				if (layer == null) return null;

				var geoserverLayerName = layer.Name;
				var baseUrl = _geoserverUrl.TrimEnd('/');

				// Gọi REST API để lấy thông tin feature type
				var featureTypeUrl = $"{baseUrl}/rest/workspaces/{_workspace}/datastores/{_datastore}/featuretypes/{geoserverLayerName}.json";
				var response = await _httpClient.GetAsync(featureTypeUrl);

				if (!response.IsSuccessStatusCode)
				{
					_logger.LogError($"Failed to get layer bounds: {response.StatusCode}");
					return null;
				}

				var content = await response.Content.ReadAsStringAsync();
				var json = JsonDocument.Parse(content);

				var featureType = json.RootElement.GetProperty("featureType");

				var result = new LayerBoundsDto();

				// Lấy native bounding box (hệ tọa độ gốc)
				if (featureType.TryGetProperty("nativeBoundingBox", out var nativeBbox))
				{
					result.NativeBounds = new double[]
					{
				nativeBbox.GetProperty("minx").GetDouble(),
				nativeBbox.GetProperty("miny").GetDouble(),
				nativeBbox.GetProperty("maxx").GetDouble(),
				nativeBbox.GetProperty("maxy").GetDouble()
					};
					result.NativeSrs = featureType.GetProperty("srs").GetString();
				}

				// Lấy lat/lon bounding box (WGS84)
				if (featureType.TryGetProperty("latLonBoundingBox", out var latLonBbox))
				{
					result.Wgs84Bounds = new double[]
					{
				latLonBbox.GetProperty("minx").GetDouble(),
				latLonBbox.GetProperty("miny").GetDouble(),
				latLonBbox.GetProperty("maxx").GetDouble(),
				latLonBbox.GetProperty("maxy").GetDouble()
					};
				}

				// Tính center
				if (result.NativeBounds != null)
				{
					result.Center = new double[]
					{
				(result.NativeBounds[0] + result.NativeBounds[2]) / 2,
				(result.NativeBounds[1] + result.NativeBounds[3]) / 2
					};
				}

				return result;
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, $"Error getting bounds from GeoServer for layer {layerId}");
				return null;
			}
		}

		/// <summary>
		/// DTO cho bounds của layer
		/// </summary>
		/// <summary>
		/// DTO cho bounds của layer từ GeoServer
		/// </summary>
		public class LayerBoundsDto
		{
			/// <summary>
			/// ID layer
			/// </summary>
			public long LayerId { get; set; }

			/// <summary>
			/// Tên layer
			/// </summary>
			public string LayerName { get; set; }

			/// <summary>
			/// Bounds trong hệ tọa độ gốc
			/// </summary>
			public double[] NativeBounds { get; set; }

			/// <summary>
			/// Hệ tọa độ gốc
			/// </summary>
			public string NativeSrs { get; set; }

			/// <summary>
			/// Bounds trong WGS84 (EPSG:4326)
			/// </summary>
			public double[] Wgs84Bounds { get; set; }

			/// <summary>
			/// Tâm layer
			/// </summary>
			public double[] Center { get; set; }

			/// <summary>
			/// Min X (bounds gốc)
			/// </summary>
			public double MinX => NativeBounds?[0] ?? 0;

			/// <summary>
			/// Min Y (bounds gốc)
			/// </summary>
			public double MinY => NativeBounds?[1] ?? 0;

			/// <summary>
			/// Max X (bounds gốc)
			/// </summary>
			public double MaxX => NativeBounds?[2] ?? 0;

			/// <summary>
			/// Max Y (bounds gốc)
			/// </summary>
			public double MaxY => NativeBounds?[3] ?? 0;
		}
		/// <summary>
		/// DTO cho thông tin GeoJSON của layer DXF
		/// </summary>
		public class DxfLayerGeoJsonDto
		{
			/// <summary>
			/// ID của layer
			/// </summary>
			public long Id { get; set; }

			/// <summary>
			/// Tên layer
			/// </summary>
			public string? Name { get; set; }
			public string? LayerType { get; set; }
			/// <summary>
			/// Mô tả layer
			/// </summary>
			public string? Description { get; set; }

			// ======================
			// URL GeoJSON
			// ======================

			/// <summary>
			/// URL GeoJSON gốc (VN-2000 / EPSG:3405)
			/// </summary>
			public string? GeoJsonUrl { get; set; }

			/// <summary>
			/// URL tải GeoJSON gốc dưới dạng file
			/// </summary>
			public string? GeoJsonDownloadUrl { get; set; }

			/// <summary>
			/// URL GeoJSON đã chuyển sang WGS84 (EPSG:4326)
			/// </summary>
			public string? GeoJsonWgs84Url { get; set; }

			/// <summary>
			/// URL tải GeoJSON đã chuyển sang WGS84 dưới dạng file
			/// </summary>
			public string? GeoJsonWgs84DownloadUrl { get; set; }

			/// <summary>
			/// URL WFS với limit (giới hạn số lượng features)
			/// </summary>
			public string? GeoJsonWithLimitUrl { get; set; }

			/// <summary>
			/// URL WFS với bbox filter
			/// </summary>
			public string? GeoJsonWithBboxUrl { get; set; }

			// ======================
			// URL dịch vụ GeoServer
			// ======================

			/// <summary>
			/// URL WMS để hiển thị trên bản đồ
			/// </summary>
			public string? WmsUrl { get; set; }

			/// <summary>
			/// URL WFS để lấy dữ liệu
			/// </summary>
			public string? WfsUrl { get; set; }

			/// <summary>
			/// URL REST API của GeoServer
			/// </summary>
			public string? RestApiUrl { get; set; }

			// ======================
			// Thông tin GeoServer
			// ======================

			/// <summary>
			/// Workspace trong GeoServer
			/// </summary>
			public string? Workspace { get; set; }

			/// <summary>
			/// Datastore trong GeoServer
			/// </summary>
			public string? Datastore { get; set; }

			/// <summary>
			/// Tên layer trong GeoServer
			/// </summary>
			public string? GeoserverLayerName { get; set; }

			// ======================
			// Thông tin dữ liệu
			// ======================

			/// <summary>
			/// Số lượng features trong layer
			/// </summary>
			public int? FeatureCount { get; set; }

			/// <summary>
			/// Hệ tọa độ gốc (VD: EPSG:3405 - VN-2000)
			/// </summary>
			public string? OriginalSrs { get; set; }

			/// <summary>
			/// Hệ tọa độ WGS84 (EPSG:4326)
			/// </summary>
			public string? Wgs84Srs { get; set; }

			/// <summary>
			/// Loại geometry (Point, LineString, Polygon, Mixed)
			/// </summary>
			public string? GeomType { get; set; }

			// ======================
			// Bounds và Center
			// ======================

			/// <summary>
			/// Bounds trong hệ tọa độ gốc (từ GeoServer)
			/// </summary>
			public double[]? OriginalBounds { get; set; }

			/// <summary>
			/// Bounds trong WGS84 (từ GeoServer)
			/// </summary>
			public double[]? Wgs84Bounds { get; set; }

			/// <summary>
			/// Tâm của layer
			/// </summary>
			public double[]? Center { get; set; }

			// ======================
			// Trạng thái và metadata
			// ======================

			/// <summary>
			/// Layer đã được publish chưa
			/// </summary>
			public bool? Published { get; set; }

			/// <summary>
			/// Thời gian cập nhật cuối
			/// </summary>
			public DateTime? LastUpdated { get; set; }

			/// <summary>
			/// Hỗ trợ chuyển đổi tọa độ không
			/// </summary>
			public bool? ConvertSupported { get; set; }

			/// <summary>
			/// Ghi chú về chuyển đổi tọa độ
			/// </summary>
			public string? ConvertNote { get; set; }

			/// <summary>
			/// Metadata bổ sung (JSON string)
			/// </summary>
			public string? Metadata { get; set; }
			public string? WmsTemplateUrl { get; set; }
		}
	}
	
}