using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using VDCD.Business.IService;
using VDCD.DataAccess;
using VDCD.Entities.DTO.Request;
using VDCD.Entities.Entities;
using static VDCD.Business.Service.GeoserverService;

namespace VDCD.Business.Service
{
	public class ProjectService : IProjectService
	{
		private readonly AppDbContext _context;
		private readonly ICacheService _cacheService;
		private readonly IRepository<Project> _repoProject;
		private readonly IActivityLogService _activityLogService;
		private readonly IGeoserverService _geoserverService;
		private readonly IRepository<Layer> _layerRepo;
		public ProjectService(AppDbContext context, ICacheService cacheService, IRepository<Project> repository,
			IActivityLogService activityLogService, IGeoserverService geoserverService, IRepository<Layer> layerRepo)
		{
			_context = context;
			_cacheService = cacheService;
			_repoProject = repository;
			_activityLogService = activityLogService;
			_geoserverService = geoserverService;
			_layerRepo = layerRepo;
		}
		public async Task<Project?> GetAsync(int id)
		{
			var cacheKey = $"project:all";
			var cached = await _cacheService.GetAsync<List<Project>>(cacheKey);
			if (cached != null)
				return cached.FirstOrDefault(x=>x.Id == id);
			var project = _repoProject.Get(true, x => x.Id == id);
			return project;
		}
		public async Task<List<Project>> GetAllAsync()
		{
/*			var cacheKey = "project:all";
			var cached = await _cacheService.GetAsync<List<Project>>(cacheKey);
			if (cached != null)
				return cached;*/
			var projects = _repoProject.Gets(true).ToList();
		//	await _cacheService.SetAsync(cacheKey, projects);
			return projects;
		}
		public async Task<bool> CreateAsync(Project project)
		{
			_repoProject.Create(project);
			_context.SaveChanges();
			await _cacheService.RemoveAsync("project:all");
			return true;
		}
		public async Task<ProjectLayerResponseDto> GetInfoLayers(int projectId)
		{
			var project = _repoProject.Get(true, x => x.Id == projectId);
			var layers = _layerRepo.Gets(false,x => x.ProjectId == projectId).ToList();
			var response = new ProjectLayerResponseDto();
			foreach (var layer in layers)
			{
				if (layer.LayerType == "raster")
				{
					var geoserverLayer = await _geoserverService.GetLayerDetailAsync(layer.Id);
					if (geoserverLayer != null)
					{
						response.RastLayer.Add(geoserverLayer);
					}
				}
				else if (layer.LayerType == "vector")
				{
					var geojson = await _geoserverService.GetDxfLayerGeoJsonAsync(layer.Id,true);
					if (geojson != null)
					{
						response.VecLayer.Add(geojson);
					}
				}
			}
			return response;
		}

		
	}
	public class ProjectLayerResponseDto
	{
		public List<GeoserverLayerResponseDto>? RastLayer { get; set; }
		public List<DxfLayerGeoJsonDto>? VecLayer { get; set; }
		public ProjectLayerResponseDto()
		{
			RastLayer = new List<GeoserverLayerResponseDto>();
			VecLayer = new List<DxfLayerGeoJsonDto>();
		}
	}
}
