using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using VDCD.Business.IService;
using VDCD.DataAccess;
using VDCD.Entities.Entities;

namespace VDCD.Business.Service
{
	public class ProjectService : IProjectService
	{
		private readonly AppDbContext _context;
		private readonly ICacheService _cacheService;
		private readonly IRepository<Project> _repoProject;
		private readonly IActivityLogService _activityLogService;
		public ProjectService(AppDbContext context, ICacheService cacheService, IRepository<Project> repository, IActivityLogService activityLogService)
		{
			_context = context;
			_cacheService = cacheService;
			_repoProject = repository;
			_activityLogService = activityLogService;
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
			var cacheKey = "project:all";
			var cached = await _cacheService.GetAsync<List<Project>>(cacheKey);
			if (cached != null)
				return cached;
			var projects = _repoProject.Gets(true).ToList();
			await _cacheService.SetAsync(cacheKey, projects);
			return projects;
		}
		public async Task<bool> CreateAsync(Project project)
		{
			_repoProject.Create(project);
			_context.SaveChanges();
			await _cacheService.RemoveAsync("project:all");
			return true;
		}
	}
}
