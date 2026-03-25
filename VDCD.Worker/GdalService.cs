using Microsoft.EntityFrameworkCore;
using NetTopologySuite;
using NetTopologySuite.Geometries;
using Newtonsoft.Json.Linq;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using VDCD.Business.IService;
using VDCD.DataAccess;
using VDCD.Entities;
using VDCD.Entities.Entities;
using VDCD.Worker;

public class GdalService
{
	private readonly AppDbContext _context;
	private readonly IRepository<Layer> _layerRepository;
	private readonly IRepository<Feature> _featureRepository;
	private readonly IGeoserverService _geoserverService;

	public GdalService(
		AppDbContext context,
		IRepository<Layer> layerRepository,
		IRepository<Feature> featureRepository,
		IGeoserverService geoserverService)
	{
		_context = context;
		_layerRepository = layerRepository;
		_featureRepository = featureRepository;
		_geoserverService = geoserverService;
	}

	public async Task ProcessAsync(VDCD.Entities.Entities.File file)
	{
		var fileName = Path.GetFileName(file.FilePath);
		var extension = Path.GetExtension(file.FileName).ToLower();

		Console.WriteLine($"⚙️ Start processing {extension} file...");

		try
		{
			if (extension == ".tif" || extension == ".tiff")
			{
				await ProcessGeoTiff(file, fileName);
			}
			else if (extension == ".dwg")
			{
				await ProcessDwg(file, fileName);
			}
			else if (extension == ".dxf")
			{
				await ProcessDxf(file, fileName);
			}
			else
			{
				throw new NotSupportedException($"File type {extension} is not supported");
			}

			file.Status = "processed";
			await _context.SaveChangesAsync();

			Console.WriteLine("✅ Processing completed");
		}
		catch (Exception ex)
		{
			file.Status = "failed";
			await _context.SaveChangesAsync();
			Console.WriteLine($"❌ Processing failed: {ex.Message}");
			throw;
		}
	}

	#region Xử lý TIF - Publish trực tiếp lên GeoServer, không lưu PostGIS
	private async Task ProcessGeoTiff(VDCD.Entities.Entities.File file, string fileName)
	{
		var fileInfo = new FileInfo(file.FilePath);
		var fileSizeMB = fileInfo.Length / (1024 * 1024);

		Console.WriteLine($"📊 TIF Info: {fileSizeMB} MB | Path: {file.FilePath}");

		// Tạo layer - chỉ dùng các trường hiện có
		var layer = new Layer
		{
			ProjectId = file.ProjectId,
			Name = Path.GetFileNameWithoutExtension(file.FileName),
			Description = $"Raster image from {file.FileName}",
			LayerType = "raster",           // Phân biệt với vector
			Srs = "EPSG:4326",
			GeomType = "raster",            // Đánh dấu là raster
			FilePath = file.FilePath,       // Quan trọng: lưu đường dẫn để GeoServer đọc
			Metadata = JsonSerializer.Serialize(new
			{
				fileSizeMB = fileSizeMB,
				originalFormat = "tif",
				publishType = "direct",
				processedAt = DateTime.UtcNow
			})
		};

		_layerRepository.Create(layer);
		await _context.SaveChangesAsync();

		try
		{
			// Lấy thông tin ảnh - lưu vào Metadata thay vì tạo trường mới
			var tifInfo = await GetTifInfo(file.FilePath);

			// Cập nhật metadata với thông tin chi tiết
			var metadata = JsonSerializer.Deserialize<Dictionary<string, object>>(layer.Metadata);
			metadata["width"] = tifInfo.Width;
			metadata["height"] = tifInfo.Height;
			metadata["numBands"] = tifInfo.NumBands;
			metadata["minX"] = tifInfo.MinX;
			metadata["minY"] = tifInfo.MinY;
			metadata["maxX"] = tifInfo.MaxX;
			metadata["maxY"] = tifInfo.MaxY;
			metadata["srs"] = tifInfo.Srs;

			layer.Metadata = JsonSerializer.Serialize(metadata);
			_layerRepository.Update(layer);
			await _context.SaveChangesAsync();

			Console.WriteLine($"   Dimensions: {tifInfo.Width}x{tifInfo.Height}, {tifInfo.NumBands} bands");
			Console.WriteLine($"   Bounds: {tifInfo.MinX}, {tifInfo.MinY}, {tifInfo.MaxX}, {tifInfo.MaxY}");

			// Tạo overview
			await CreateOverviews(file.FilePath);

			// Publish lên GeoServer
		//	var published = await _geoserverService.PublishDirectRasterAsync(layer);
			var published = await _geoserverService.PublishDirectRasterWithGWCAsync(layer);

			if (published)
			{
				Console.WriteLine($"✅ TIF published directly to GeoServer: {layer.Name}");
			}
			else
			{
				throw new Exception("Failed to publish to GeoServer");
			}
		}
		catch (Exception ex)
		{
			Console.WriteLine($"❌ Error processing TIF: {ex.Message}");
			throw;
		}
	}

	private async Task<TifInfo> GetTifInfo(string filePath)
	{
		var dockerPath = GetDockerPath(filePath);
		var cmd = $"docker exec vdcd-gdal gdalinfo -json {dockerPath}";
		var result = RunCommand(cmd);

		if (!result.Success)
			throw new Exception($"Failed to get TIF info: {result.Error}");

		var json = JObject.Parse(result.Output);

		// Lấy bounds từ GeoTransform
		var geoTransform = json["geoTransform"]?.Select(t => t.Value<double>()).ToList();
		double minX = 0, minY = 0, maxX = 0, maxY = 0;

		if (geoTransform != null && geoTransform.Count >= 6)
		{
			var width = json["size"][0].Value<int>();
			var height = json["size"][1].Value<int>();

			minX = geoTransform[0];
			maxY = geoTransform[3];
			maxX = minX + geoTransform[1] * width;
			minY = maxY + geoTransform[5] * height;
		}

		return new TifInfo
		{
			Width = json["size"][0].Value<int>(),
			Height = json["size"][1].Value<int>(),
			NumBands = json["bands"].Count(),
			FileSizeMB = new FileInfo(filePath).Length / (1024 * 1024),
			Srs = json["coordinateSystem"]?["wkt"]?.ToString() ?? "EPSG:4326",
			MinX = minX,
			MinY = minY,
			MaxX = maxX,
			MaxY = maxY
		};
	}

	private async Task CreateOverviews(string filePath)
	{
		var dockerPath = GetDockerPath(filePath);
		// Tạo pyramid với các mức zoom 2,4,8,16,32,64,128
		var cmd = $"docker exec vdcd-gdal gdaladdo -r average {dockerPath} 2 4 8 16 32 64 128";
		var result = RunCommand(cmd);

		if (!result.Success)
		{
			Console.WriteLine($"⚠️ Warning: Could not create overviews: {result.Error}");
		}
		else
		{
			Console.WriteLine("✅ Overviews created for faster zoom");
		}
	}
	#endregion

	#region Xử lý DWG/DXF - Vector với màu sắc
	private async Task ProcessDwg(VDCD.Entities.Entities.File file, string fileName)
	{
		await ProcessCadFile(file, fileName, "dwg");
	}

	#region Xử lý DXF - Lưu vào PostGIS

	/// <summary>
	/// Xử lý DXF: Chuyển đổi -> Lưu PostGIS -> Publish lên GeoServer
	/// </summary>
	private async Task ProcessDxf(VDCD.Entities.Entities.File file, string fileName)
	{
		var layer = new Layer
		{
			ProjectId = file.ProjectId,
			FileId = file.Id,
			Name = Path.GetFileNameWithoutExtension(file.FileName),
			Description = $"DXF layer from {file.FileName}",
			LayerType = "vector",
			Srs = "EPSG:3405",  // 🔥 THAY ĐỔI: Dùng VN-2000 thay vì 4326
			GeomType = "mixed"
		};

		_layerRepository.Create(layer);
		await _context.SaveChangesAsync();

		var outputDir = Path.GetDirectoryName(file.FilePath);
		var tempDir = Path.Combine(outputDir, "temp");

		if (!Directory.Exists(tempDir))
			Directory.CreateDirectory(tempDir);

		var geojsonFile = Path.Combine(outputDir, $"{layer.Id}.geojson");
		var finalFile = Path.Combine(outputDir, $"{layer.Id}_4326.geojson");

		try
		{
			Console.WriteLine($"📥 Reading DXF file: {file.FilePath}");
			Console.WriteLine($"   File size: {new FileInfo(file.FilePath).Length / 1024.0:F2} KB");

			var dockerFileName = Path.GetFileName(file.FilePath);
			var dockerGeojsonName = Path.GetFileName(geojsonFile);
			var dockerFinalName = Path.GetFileName(finalFile);

			// ======================
			// Bước 1: Lấy thông tin DXF (bounds)
			// ======================
			var dxfInfo = await GetDxfInfo(file.FilePath);
			Console.WriteLine($"   Bounds: {dxfInfo.MinX:F2}, {dxfInfo.MinY:F2}, {dxfInfo.MaxX:F2}, {dxfInfo.MaxY:F2}");

			// 🔥 QUAN TRỌNG: Lưu bounds VN-2000 vào metadata
			layer.Metadata = JsonSerializer.Serialize(new
			{
				sourceFile = file.FileName,
				originalBounds = new { dxfInfo.MinX, dxfInfo.MinY, dxfInfo.MaxX, dxfInfo.MaxY },
				originalSrs = "EPSG:3405",
				layerCount = dxfInfo.LayerCount,
				entityCount = dxfInfo.EntityCount,
				entityTypes = dxfInfo.EntityTypes,
				has3D = dxfInfo.Has3D,
				processedAt = DateTime.UtcNow
			});
			_layerRepository.Update(layer);
			await _context.SaveChangesAsync();

			// ======================
			// Bước 2: Chuyển đổi DXF sang GeoJSON (giữ nguyên tọa độ VN-2000)
			// ======================
			Console.WriteLine("🔄 Converting DXF to GeoJSON...");

			var convertCmd = $"docker exec vdcd-gdal ogr2ogr -f GeoJSON /data/{dockerGeojsonName} /data/{dockerFileName}";

			var convertResult = RunCommand(convertCmd);

			if (!convertResult.Success || !System.IO.File.Exists(geojsonFile))
			{
				throw new Exception($"DXF to GeoJSON conversion failed: {convertResult.Error}");
			}
			Console.WriteLine("   ✅ Converted to GeoJSON");

			// 🔥 BỎ QUA BƯỚC CHUYỂN ĐỔI SANG 4326, GIỮ NGUYÊN VN-2000
			// Vì chúng ta sẽ import trực tiếp tọa độ VN-2000 vào PostGIS với SRID=3405

			// ======================
			// Bước 3: Import vào PostGIS với SRID=3405 (VN-2000)
			// ======================
			Console.WriteLine("💾 Importing to PostGIS with SRID=3405 (VN-2000)...");
			await ImportDxfToPostgisWithSrid(geojsonFile, layer.Id, dxfInfo, 3405);

			// ======================
			// Bước 4: Đếm số features đã import
			// ======================
			var featureCount = _featureRepository.Gets(false, x => x.LayerId == layer.Id).Count();
			Console.WriteLine($"   ✅ Imported {featureCount} features to PostGIS with VN-2000 coordinates");

			// ======================
			// Bước 5: Publish lên GeoServer (giữ SRID VN-2000)
			// ======================
			Console.WriteLine("🌐 Publishing to GeoServer with VN-2000 CRS...");

			// 🔥 SỬA: Gọi method publish với tham số srid=3405
			var published = await _geoserverService.PublishVectorLayerWithSridAsync(layer.Id, 3405);

			if (published)
			{
				Console.WriteLine($"✅ DXF processed successfully: {layer.Name}");
				_layerRepository.Update(layer);
				await _context.SaveChangesAsync();
			}
			else
			{
				throw new Exception("Failed to publish to GeoServer");
			}
		}
		catch (Exception ex)
		{
			Console.WriteLine($"❌ Error processing DXF: {ex.Message}");
			_layerRepository.Update(layer);
			await _context.SaveChangesAsync();
			throw;
		}
		finally
		{
			try
			{
				if (System.IO.File.Exists(geojsonFile)) System.IO.File.Delete(geojsonFile);
				if (System.IO.File.Exists(finalFile)) System.IO.File.Delete(finalFile);
				if (Directory.Exists(tempDir) && !Directory.EnumerateFileSystemEntries(tempDir).Any())
					Directory.Delete(tempDir);
			}
			catch { }
		}
	}
	/// <summary>
	/// Import DXF vào PostGIS với SRID xác định
	/// </summary>
	private async Task ImportDxfToPostgisWithSrid(string geojsonPath, long layerId, DxfInfo dxfInfo, int targetSrid)
	{
		var geojson = await System.IO.File.ReadAllTextAsync(geojsonPath);
		var geoJsonObject = JObject.Parse(geojson);
		var features = geoJsonObject["features"] as JArray;

		if (features == null || features.Count == 0)
		{
			Console.WriteLine("⚠️ No features found in DXF");
			return;
		}

		Console.WriteLine($"   Processing {features.Count} features with SRID={targetSrid}...");

		var featuresBatch = new List<Feature>();
		int count = 0;
		var stats = new Dictionary<string, int>();
		var errors = new List<string>();

		foreach (var feature in features)
		{
			var properties = feature["properties"] as JObject;
			var geometry = feature["geometry"]?.ToString();

			if (string.IsNullOrEmpty(geometry)) continue;

			var geomType = feature["geometry"]?["type"]?.ToString() ?? "Unknown";
			stats[geomType] = stats.GetValueOrDefault(geomType) + 1;

			try
			{
				var reader = new NetTopologySuite.IO.GeoJsonReader();
				var geom = reader.Read<Geometry>(geometry);

				// 🔥 QUAN TRỌNG: Set SRID cho geometry
				if (geom != null && geom.SRID == 0)
				{
					geom.SRID = targetSrid;
				}

				// Xử lý geometry (chuyển 3D sang 2D nếu cần)
				/*if (geom.HasZ)
				{
					geom = FlattenGeometry(geom);
				}*/
				if (geom.HasZDimension())  // Sử dụng extension method
				{
					Console.WriteLine($"   Converting 3D to 2D for feature {count}");
					geom = FlattenGeometry(geom);
				}
				// Lấy màu sắc từ DXF properties
				var colors = ExtractColorFromDxfProperties(properties);

				// Xây dựng properties đầy đủ
				if (properties == null)
					properties = new JObject();

				properties["dxf_layer"] = properties["Layer"]?.ToString() ?? "0";
				properties["dxf_entity"] = properties["Entity"]?.ToString() ?? geomType;
				properties["dxf_color"] = properties["Color"]?.ToString() ?? "7";
				properties["dxf_linetype"] = properties["Linetype"]?.ToString() ?? "Continuous";
				properties["dxf_lineweight"] = properties["LineWeight"]?.ToString() ?? "Default";
				properties["fill_color"] = colors.fill;
				properties["stroke_color"] = colors.stroke;
				properties["stroke_width"] = properties["dxf_lineweight"]?.ToString() == "Default" ? 1 : 2;
				properties["fill_opacity"] = 0.6;
				properties["display_name"] = properties["dxf_layer"]?.ToString() ??
											  properties["Name"]?.ToString() ??
											  $"{geomType}_{count}";

				// 🔥 THÊM SRID VÀO PROPERTIES
				properties["srid"] = targetSrid.ToString();

				var dbFeature = new Feature
				{
					LayerId = layerId,
					Properties = properties.ToString(Newtonsoft.Json.Formatting.None),
					Geom = geom
				};

				featuresBatch.Add(dbFeature);
				count++;

				if (count % 500 == 0)
				{
					await FlushFeaturesBatch(featuresBatch);
					Console.WriteLine($"      Saved {count} features...");
				}
			}
			catch (Exception ex)
			{
				errors.Add($"Feature {count}: {ex.Message}");
				if (errors.Count <= 10)
				{
					Console.WriteLine($"      ⚠️ Error: {ex.Message}");
				}
			}
		}

		if (featuresBatch.Any())
		{
			await FlushFeaturesBatch(featuresBatch);
		}

		Console.WriteLine($"   📊 Statistics:");
		Console.WriteLine($"      Total features: {count}");
		Console.WriteLine($"      SRID: {targetSrid}");
		foreach (var stat in stats.OrderByDescending(x => x.Value))
		{
			Console.WriteLine($"      - {stat.Key}: {stat.Value}");
		}
		if (errors.Any())
		{
			Console.WriteLine($"      ⚠️ Errors: {errors.Count}");
		}
	}
	// Cách 1: Kiểm tra thông qua CoordinateSequence
	// Thêm method debug
	private void DebugGeometryInfo(Geometry geom, string featureId)
	{
		if (geom == null) return;

		Console.WriteLine($"   Debug - Feature {featureId}:");
		Console.WriteLine($"      Type: {geom.GeometryType}");
		Console.WriteLine($"      SRID: {geom.SRID}");
		Console.WriteLine($"      NumPoints: {geom.NumPoints}");

		// Kiểm tra coordinates đầu tiên
		var firstCoord = geom.Coordinates.FirstOrDefault();
		if (firstCoord != null)
		{
			Console.WriteLine($"      First coordinate: X={firstCoord.X}, Y={firstCoord.Y}, Z={firstCoord.Z}");
		}

		// Kiểm tra cụ thể theo từng loại
		if (geom is Point point)
		{
			Console.WriteLine($"      Point HasZ (via sequence): {point.CoordinateSequence?.HasZ}");
			Console.WriteLine($"      Point Sequence Ordinates: {point.CoordinateSequence?.Ordinates}");
		}
		else if (geom is LineString line)
		{
			Console.WriteLine($"      LineString HasZ (via sequence): {line.CoordinateSequence?.HasZ}");
			Console.WriteLine($"      LineString Sequence Ordinates: {line.CoordinateSequence?.Ordinates}");
		}
		else if (geom is Polygon poly)
		{
			Console.WriteLine($"      Polygon ExteriorRing HasZ: {poly.ExteriorRing?.CoordinateSequence?.HasZ}");
		}
	}
	private bool HasZDimension(Geometry geom)
	{
		if (geom.IsEmpty) return false;

		var coordinates = geom.Coordinates;
		if (coordinates.Length == 0) return false;

		// Kiểm tra coordinate đầu tiên có Z value không
		return !double.IsNaN(coordinates[0].Z);
	}

	// Hoặc cách 2: Ép kiểu và kiểm tra
	/// <summary>
	/// Lấy thông tin từ DXF file
	/// </summary>
	/// <summary>
	/// Lấy thông tin từ DXF file
	/// </summary>
	private async Task<DxfInfo> GetDxfInfo(string dxfPath)
	{
		var dockerPath = GetDockerPath(dxfPath);

		// Dùng ogrinfo để lấy thông tin
		var cmd = $"docker exec vdcd-gdal ogrinfo -so -al {dockerPath}";
		var result = RunCommand(cmd);

		var dxfInfo = new DxfInfo();

		if (result.Success)
		{
			var output = result.Output;
			Console.WriteLine($"📋 DXF Info output: {output}");

			// Parse bounds - format: "Extent: (592445.596871, 2058099.581316) - (599155.300041, 2063528.586313)"
			var extentMatch = Regex.Match(output, @"Extent:\s*\(([-\d.]+),\s*([-\d.]+)\)\s*-\s*\(([-\d.]+),\s*([-\d.]+)\)");
			if (extentMatch.Success)
			{
				dxfInfo.MinX = double.Parse(extentMatch.Groups[1].Value);
				dxfInfo.MinY = double.Parse(extentMatch.Groups[2].Value);
				dxfInfo.MaxX = double.Parse(extentMatch.Groups[3].Value);
				dxfInfo.MaxY = double.Parse(extentMatch.Groups[4].Value);
				Console.WriteLine($"   Bounds: {dxfInfo.MinX}, {dxfInfo.MinY}, {dxfInfo.MaxX}, {dxfInfo.MaxY}");
			}
			else
			{
				Console.WriteLine("   ⚠️ Could not parse bounds from output");
			}

			// Đếm số feature (entities) từ dòng "Feature Count: 3179"
			var featureCountMatch = Regex.Match(output, @"Feature Count:\s*(\d+)");
			if (featureCountMatch.Success)
			{
				dxfInfo.EntityCount = int.Parse(featureCountMatch.Groups[1].Value);
				Console.WriteLine($"   Entity count: {dxfInfo.EntityCount}");
			}

			// Lấy danh sách layer từ output
			// DXF layers thường hiển thị trong phần "Layer name: xxx"
			var layerMatches = Regex.Matches(output, @"Layer name:\s*'([^']+)'");
			if (layerMatches.Count > 0)
			{
				dxfInfo.Layers = layerMatches
					.Select(m => m.Groups[1].Value)
					.Where(l => !string.IsNullOrEmpty(l))
					.Distinct()
					.ToList();
				dxfInfo.LayerCount = dxfInfo.Layers.Count;
				Console.WriteLine($"   Layers: {string.Join(", ", dxfInfo.Layers.Take(5))}{(dxfInfo.Layers.Count > 5 ? "..." : "")}");
			}
			else
			{
				// Fallback: tìm kiếm theo pattern khác
				var altLayerMatches = Regex.Matches(output, @"Layer:\s*'([^']+)'");
				if (altLayerMatches.Count > 0)
				{
					dxfInfo.Layers = altLayerMatches
						.Select(m => m.Groups[1].Value)
						.Distinct()
						.ToList();
					dxfInfo.LayerCount = dxfInfo.Layers.Count;
				}
			}

			// Thống kê loại entity dựa trên Geometry type
			// Trong output của DXF, geometry type có thể là: Point, Line String, Polygon, Multi...
			var geomMatches = Regex.Matches(output, @"Geometry:\s*([A-Za-z\s]+)");
			var geomTypes = new List<string>();
			foreach (Match match in geomMatches)
			{
				var geomType = match.Groups[1].Value.Trim();
				if (!string.IsNullOrEmpty(geomType) && geomType != "Unknown")
				{
					geomTypes.Add(geomType);
				}
			}

			dxfInfo.EntityTypes = geomTypes
				.GroupBy(x => x)
				.ToDictionary(g => g.Key, g => g.Count());

			if (dxfInfo.EntityTypes.Any())
			{
				Console.WriteLine($"   Geometry types: {string.Join(", ", dxfInfo.EntityTypes.Select(kv => $"{kv.Key}({kv.Value})"))}");
			}

			// Kiểm tra 3D - tìm trong output có Z coordinate không
			dxfInfo.Has3D = output.Contains("Z:") ||
							output.Contains("Z Dimension") ||
							Regex.IsMatch(output, @"\bZ\s*=\s*[-\d.]+");
			Console.WriteLine($"   Has 3D: {dxfInfo.Has3D}");

			// Lấy SRS - tìm EPSG code
			var srsMatch = Regex.Match(output, @"EPSG:(\d+)");
			if (srsMatch.Success)
			{
				dxfInfo.Srs = $"EPSG:{srsMatch.Groups[1].Value}";
			}
			else
			{
				// Mặc định là EPSG:4326 (WGS84)
				dxfInfo.Srs = "EPSG:4326";
			}
			Console.WriteLine($"   SRS: {dxfInfo.Srs}");

			// Nếu không có bounds, thử lấy từ Extent của feature đầu tiên
			if (dxfInfo.MinX == 0 && dxfInfo.MaxX == 0)
			{
				var extentAltMatch = Regex.Match(output, @"Extent:\s*\(([-\d.]+),\s*([-\d.]+)\)\s*-\s*\(([-\d.]+),\s*([-\d.]+)\)");
				if (extentAltMatch.Success)
				{
					dxfInfo.MinX = double.Parse(extentAltMatch.Groups[1].Value);
					dxfInfo.MinY = double.Parse(extentAltMatch.Groups[2].Value);
					dxfInfo.MaxX = double.Parse(extentAltMatch.Groups[3].Value);
					dxfInfo.MaxY = double.Parse(extentAltMatch.Groups[4].Value);
				}
				else
				{
					// Fallback bounds cho Việt Nam
					dxfInfo.MinX = 105.0;
					dxfInfo.MinY = 18.0;
					dxfInfo.MaxX = 106.0;
					dxfInfo.MaxY = 20.0;
					Console.WriteLine($"   Using fallback bounds: {dxfInfo.MinX}, {dxfInfo.MinY}, {dxfInfo.MaxX}, {dxfInfo.MaxY}");
				}
			}
		}
		else
		{
			Console.WriteLine($"   ❌ Failed to get DXF info: {result.Error}");

			// Fallback values
			dxfInfo.MinX = 105.0;
			dxfInfo.MinY = 18.0;
			dxfInfo.MaxX = 106.0;
			dxfInfo.MaxY = 20.0;
			dxfInfo.EntityCount = 0;
			dxfInfo.LayerCount = 0;
			dxfInfo.Has3D = false;
			dxfInfo.Srs = "EPSG:4326";
		}

		return dxfInfo;
	}

	/// <summary>
	/// Import DXF vào PostGIS
	/// </summary>

	/// <summary>
	/// Trích xuất màu từ properties DXF
	/// </summary>
	private (string fill, string stroke) ExtractColorFromDxfProperties(JObject properties)
	{
		if (properties == null) return ("#CCCCCC", "#666666");

		// Lấy màu từ DXF properties
		var colorIndex = properties["Color"]?.ToString() ?? "7";
		var layerName = properties["Layer"]?.ToString() ?? "";

		// Màu theo AutoCAD Color Index (ACI)
		var aciColors = new Dictionary<string, string>
		{
			["1"] = "#FF0000",     // Red
			["2"] = "#FFFF00",     // Yellow
			["3"] = "#00FF00",     // Green
			["4"] = "#00FFFF",     // Cyan
			["5"] = "#0000FF",     // Blue
			["6"] = "#FF00FF",     // Magenta
			["7"] = "#FFFFFF",     // White/Black
			["8"] = "#808080",     // Gray
			["9"] = "#C0C0C0",     // Light gray
			["10"] = "#FFA500",    // Orange
			["11"] = "#FFD700",    // Gold
			["12"] = "#00FF00",    // Bright green
			["13"] = "#00FFFF",    // Light cyan
			["14"] = "#FF00FF",    // Light magenta
			["15"] = "#000000"     // Black
		};

		// Màu theo tên layer (ưu tiên)
		var layerColors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
		{
			["CT"] = "#90EE90",      // Light green
			["LÔ"] = "#90EE90",      // Light green
			["ĐẤT"] = "#90EE90",     // Light green
			["ĐƯỜNG"] = "#D3D3D3",   // Light gray
			["ROAD"] = "#D3D3D3",    // Light gray
			["SÔNG"] = "#87CEEB",    // Sky blue
			["HỒ"] = "#87CEEB",      // Sky blue
			["CÂY"] = "#228B22",     // Forest green
			["TREE"] = "#228B22",    // Forest green
			["TRƯỜNG"] = "#FFB6C1", // Light pink
			["SCHOOL"] = "#FFB6C1"   // Light pink
		};

		// Tìm màu theo tên layer
		foreach (var kvp in layerColors)
		{
			if (layerName.Contains(kvp.Key, StringComparison.OrdinalIgnoreCase))
			{
				var color = kvp.Value;
				return (color, DarkenColor(color));
			}
		}

		// Fallback theo ACI
		var fillColor = aciColors.GetValueOrDefault(colorIndex, "#CCCCCC");
		var strokeColor = DarkenColor(fillColor);

		return (fillColor, strokeColor);
	}

	/// <summary>
	/// Làm tối màu để làm viền
	/// </summary>
	private string DarkenColor(string hexColor)
	{
		if (hexColor.Length != 7) return "#666666";

		var r = Convert.ToInt32(hexColor.Substring(1, 2), 16);
		var g = Convert.ToInt32(hexColor.Substring(3, 2), 16);
		var b = Convert.ToInt32(hexColor.Substring(5, 2), 16);

		r = (int)(r * 0.7);
		g = (int)(g * 0.7);
		b = (int)(b * 0.7);

		return $"#{r:X2}{g:X2}{b:X2}";
	}

	/// <summary>
	/// Flush batch features to database
	/// </summary>
	private async Task FlushFeaturesBatch(List<Feature> batch)
	{
		foreach (var feature in batch)
		{
			_featureRepository.Create(feature);
		}
		await _context.SaveChangesAsync();
		batch.Clear();
	}

	/// <summary>
	/// Chuyển geometry 3D sang 2D
	/// </summary>
	private Geometry FlattenGeometry(Geometry geom)
	{
		if (geom is Polygon polygon)
		{
			var shell = FlattenLinearRing(polygon.Shell);
			var holes = polygon.Holes.Select(h => FlattenLinearRing(h)).ToArray();
			return new Polygon(shell, holes);
		}
		else if (geom is LineString line)
		{
			var coords = line.Coordinates.Select(c => new Coordinate(c.X, c.Y)).ToArray();
			return new LineString(coords);
		}
		else if (geom is Point point)
		{
			return new Point(point.X, point.Y);
		}
		else if (geom is MultiPolygon multiPolygon)
		{
			var polygons = multiPolygon.Geometries.Select(g => FlattenGeometry(g) as Polygon).ToArray();
			return new MultiPolygon(polygons);
		}
		else if (geom is MultiLineString multiLine)
		{
			var lines = multiLine.Geometries.Select(g => FlattenGeometry(g) as LineString).ToArray();
			return new MultiLineString(lines);
		}
		else if (geom is GeometryCollection collection)
		{
			var geometries = collection.Geometries.Select(g => FlattenGeometry(g)).ToArray();
			return new GeometryCollection(geometries);
		}

		return geom;
	}

	private LinearRing FlattenLinearRing(LinearRing ring)
	{
		var coords = ring.Coordinates.Select(c => new Coordinate(c.X, c.Y)).ToArray();
		return new LinearRing(coords);
	}


	#endregion

	#region Helper Classes

	private class DxfInfo
	{
		public double MinX { get; set; }
		public double MinY { get; set; }
		public double MaxX { get; set; }
		public double MaxY { get; set; }
		public int LayerCount { get; set; }
		public List<string> Layers { get; set; } = new List<string>();
		public int EntityCount { get; set; }
		public Dictionary<string, int> EntityTypes { get; set; } = new Dictionary<string, int>();
		public bool Has3D { get; set; }
		public string Srs { get; set; } = "EPSG:4326";
	}

	#endregion

	private async Task ProcessCadFile(VDCD.Entities.Entities.File file, string fileName, string fileType)
	{
		var layer = new Layer
		{
			ProjectId = file.ProjectId,
			FileId = file.Id,
			Name = Path.GetFileNameWithoutExtension(file.FileName),
			Description = $"{fileType.ToUpper()} layer from {file.FileName}",
			LayerType = "vector",
			Srs = "EPSG:4326",
			GeomType = "mixed"
		};

		_layerRepository.Create(layer);
		await _context.SaveChangesAsync();

		var outputDir = Path.GetDirectoryName(file.FilePath);
		var geojsonFile = Path.Combine(outputDir, $"{layer.Id}.geojson");
		var finalFile = Path.Combine(outputDir, $"{layer.Id}_4326.geojson");

		try
		{
			Console.WriteLine($"📥 Reading {fileType.ToUpper()} file: {file.FilePath}");

			var dockerFileName = Path.GetFileName(file.FilePath);
			var dockerGeojsonName = Path.GetFileName(geojsonFile);

			// Chuyển đổi CAD sang GeoJSON với giữ màu sắc
			var cmd1 = $@"docker exec vdcd-gdal ogr2ogr 
                -f GeoJSON 
                /data/{dockerGeojsonName} 
                /data/{dockerFileName} 
                -lco COORDINATE_PRECISION=6 
                -preserve_fid 
                -skipfailures";

			Console.WriteLine($"🔄 Converting {fileType.ToUpper()} to GeoJSON...");
			var result1 = RunCommand(cmd1);

			if (!result1.Success || !System.IO.File.Exists(geojsonFile))
			{
				throw new Exception($"Conversion failed: {result1.Error}");
			}

			// Chuyển đổi sang EPSG:4326
			var dockerFinalName = Path.GetFileName(finalFile);
			var cmd2 = $"docker exec vdcd-gdal ogr2ogr -t_srs EPSG:4326 /data/{dockerFinalName} /data/{dockerGeojsonName}";
			var result2 = RunCommand(cmd2);

			string importFile = geojsonFile;
			if (result2.Success && System.IO.File.Exists(finalFile))
			{
				importFile = finalFile;
				Console.WriteLine("✅ Reprojected to EPSG:4326");
			}

			// Import vào database với màu sắc
			await ImportCadToFeatures(importFile, layer.Id);

			// Publish vector lên GeoServer
			await _geoserverService.PublishVectorLayerAsync(layer.Id);

			Console.WriteLine($"✅ Successfully processed {fileType.ToUpper()} file");
		}
		catch (Exception ex)
		{
			Console.WriteLine($"❌ Error: {ex.Message}");
			throw;
		}
		finally
		{
			if (System.IO.File.Exists(geojsonFile))
				System.IO.File.Delete(geojsonFile);
			if (System.IO.File.Exists(finalFile))
				System.IO.File.Delete(finalFile);
		}
	}

	private async Task ImportCadToFeatures(string geojsonPath, long layerId)
	{
		var geojson = await System.IO.File.ReadAllTextAsync(geojsonPath);
		var geoJsonObject = JObject.Parse(geojson);
		var features = geoJsonObject["features"] as JArray;

		if (features == null || features.Count == 0)
		{
			Console.WriteLine("⚠️ No features found");
			return;
		}

		var featuresBatch = new List<Feature>();
		int count = 0;

		foreach (var feature in features)
		{
			var properties = feature["properties"] as JObject;
			var geometry = feature["geometry"]?.ToString();

			if (string.IsNullOrEmpty(geometry)) continue;

			// Xác định màu sắc từ properties CAD
			var colors = ExtractColorFromCad(properties);

			// Thêm màu sắc vào properties
			properties["fill_color"] = colors.fill;
			properties["stroke_color"] = colors.stroke;
			properties["stroke_width"] = 2;
			properties["fill_opacity"] = 0.7;

			// Lấy tên đối tượng
			properties["name"] = properties["Layer"]?.ToString() ??
								 properties["Name"]?.ToString() ??
								 $"Object_{count}";

			try
			{
				var reader = new NetTopologySuite.IO.GeoJsonReader();
				var geom = reader.Read<Geometry>(geometry);

				var dbFeature = new Feature
				{
					LayerId = layerId,
					Properties = properties?.ToString() ?? "{}",
					Geom = geom
				};

				featuresBatch.Add(dbFeature);
				count++;

				if (count % 500 == 0)
				{
					foreach (var f in featuresBatch)
						_featureRepository.Create(f);
					await _context.SaveChangesAsync();
					featuresBatch.Clear();
					Console.WriteLine($"  ✅ Saved {count} features...");
				}
			}
			catch (Exception ex)
			{
				Console.WriteLine($"  ⚠️ Error: {ex.Message}");
			}
		}

		if (featuresBatch.Any())
		{
			foreach (var f in featuresBatch)
				_featureRepository.Create(f);
			await _context.SaveChangesAsync();
		}

		Console.WriteLine($"  ✅ Total: {count} features");
	}

	private (string fill, string stroke) ExtractColorFromCad(JObject properties)
	{
		var layerName = properties["Layer"]?.ToString() ?? "";

		// Mapping màu theo tên layer
		if (layerName.Contains("CT.") || layerName.Contains("Lô"))
			return ("#90EE90", "#228B22");

		if (layerName.Contains("Đường") || layerName.Contains("Road") || layerName.Contains("DT."))
			return ("#D3D3D3", "#8B4513");

		if (layerName.Contains("Sông") || layerName.Contains("River") || layerName.Contains("Hồ"))
			return ("#87CEEB", "#0000FF");

		if (layerName.Contains("Cây") || layerName.Contains("Tree"))
			return ("#228B22", "#006400");

		if (layerName.Contains("Trường") || layerName.Contains("School"))
			return ("#FFB6C1", "#FF69B4");

		if (layerName.Contains("Hưng") || layerName.Contains("Lam"))
			return ("#FFD700", "#B8860B");

		return ("#CCCCCC", "#666666");
	}
	#endregion

	#region Helper Methods
	private string GetDockerPath(string filePath)
	{
		return $"/data/{Path.GetFileName(filePath)}";
	}

	private CommandResult RunCommand(string cmd)
	{
		var process = new Process();
		process.StartInfo.FileName = "cmd.exe";
		process.StartInfo.Arguments = "/c " + cmd;
		process.StartInfo.RedirectStandardOutput = true;
		process.StartInfo.RedirectStandardError = true;
		process.StartInfo.UseShellExecute = false;
		process.StartInfo.CreateNoWindow = true;

		process.Start();

		var output = process.StandardOutput.ReadToEnd();
		var error = process.StandardError.ReadToEnd();

		process.WaitForExit();

		if (!string.IsNullOrEmpty(output))
			Console.WriteLine(output);

		if (!string.IsNullOrEmpty(error))
			Console.WriteLine("⚠️ " + error);

		return new CommandResult
		{
			Success = process.ExitCode == 0,
			Output = output,
			Error = error,
			ExitCode = process.ExitCode
		};
	}
	#endregion

	#region Helper Classes
	private class TifInfo
	{
		public int Width { get; set; }
		public int Height { get; set; }
		public int NumBands { get; set; }
		public long FileSizeMB { get; set; }
		public string Srs { get; set; }
		public double MinX { get; set; }
		public double MinY { get; set; }
		public double MaxX { get; set; }
		public double MaxY { get; set; }
	}

	private class CommandResult
	{
		public bool Success { get; set; }
		public string Output { get; set; }
		public string Error { get; set; }
		public int ExitCode { get; set; }
	}

	#endregion
}

public static class GeometryExtensions
{
	/// <summary>
	/// Kiểm tra geometry có chứa tọa độ Z (3D) hay không
	/// </summary>
	public static bool HasZDimension(this Geometry geom)
	{
		if (geom == null || geom.IsEmpty) return false;

		// Xử lý theo từng loại geometry cụ thể
		switch (geom)
		{
			case Point point:
				return point.CoordinateSequence?.HasZ == true;

			case LineString lineString:
				return lineString.CoordinateSequence?.HasZ == true;

			case Polygon polygon:
				// Kiểm tra exterior ring
				if (polygon.ExteriorRing?.CoordinateSequence?.HasZ == true)
					return true;

				// Kiểm tra interior rings (holes)
				foreach (var hole in polygon.Holes)
				{
					if (hole.CoordinateSequence?.HasZ == true)
						return true;
				}
				return false;

			case MultiPoint multiPoint:
				foreach (var pointGeo in multiPoint.Geometries)
				{
					if (pointGeo is Point p && p.CoordinateSequence?.HasZ == true)
						return true;
				}
				return false;

			case MultiLineString multiLineString:
				foreach (var lineGeo in multiLineString.Geometries)
				{
					if (lineGeo is LineString l && l.CoordinateSequence?.HasZ == true)
						return true;
				}
				return false;

			case MultiPolygon multiPolygon:
				foreach (var polyGeo in multiPolygon.Geometries)
				{
					if (polyGeo is Polygon p && p.HasZDimension())
						return true;
				}
				return false;

			case GeometryCollection collection:
				foreach (var geomItem in collection.Geometries)
				{
					if (geomItem.HasZDimension())
						return true;
				}
				return false;

			default:
				// Fallback: kiểm tra qua Coordinates array
				var coords = geom.Coordinates;
				if (coords.Length == 0) return false;
				return !double.IsNaN(coords[0].Z);
		}
	}

	/// <summary>
	/// Clone geometry (vì Geometry trong NetTopologySuite đã có phương thức Clone)
	/// </summary>
	public static Geometry CloneGeometry(this Geometry geom)
	{
		if (geom == null) return null;
		return geom.Copy(); // Sử dụng Copy() thay vì Clone()
	}
}