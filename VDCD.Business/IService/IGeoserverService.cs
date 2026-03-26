using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using VDCD.Entities.DTO.Request;
using VDCD.Entities.Entities;
using static VDCD.Business.Service.GeoserverService;

namespace VDCD.Business.IService
{
	public interface IGeoserverService
	{
		// Kiểm tra kết nối
		Task<bool> TestConnectionAsync();

		// Workspace
		Task<bool> CreateWorkspaceAsync(string workspaceName);

		// Publish layer
		Task<bool> PublishLayerAsync(long layerId);
		Task<bool> UnpublishLayerAsync(long layerId);

		// Lấy thông tin
		Task<TileInfoDto> GetTileInfoAsync(long layerId);
		Task<List<GeoserverLayerResponseDto>> GetPublishedLayersAsync();
		Task<GeoserverLayerResponseDto> GetLayerDetailAsync(long layerId);
		Task<bool> PublishDirectRasterAsync(Layer layer);
		Task<bool> PublishVectorLayerAsync(long layerId);
		Task<bool> PublishDirectRasterWithGWCAsync(Layer layer);
		Task<bool> SeedCacheAsync(long layerId, int minZoom = 0, int maxZoom = 22);
		Task<bool> ApplyTransparentStyleAsync(long layerId);
		Task<bool> TruncateCacheAsync(string workspace, string layerName);
		Task<bool> RemoveWhiteBackgroundAsync(long layerId);
		Task<bool> PublishVectorLayerWithSridAsync(long layerId, int srid = 3405);
		Task<DxfLayerGeoJsonDto> GetDxfLayerGeoJsonAsync(long layerId, bool convertToWgs84 = true);
	}
}
