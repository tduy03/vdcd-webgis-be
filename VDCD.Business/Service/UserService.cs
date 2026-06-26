
using Microsoft.Extensions.Caching.Distributed;
using System.Text.Json;
using VDCD.Business.Helper;
using VDCD.Business.IService;
using VDCD.DataAccess;
using VDCD.Entities.DTO.Request;
using VDCD.Entities.DTO.Response;
using VDCD.Entities.Entities;

namespace VDCD.Business.Service
{
	public class UserService : IUserService
	{
		private readonly IRepository<User> _repo;
		private readonly AppDbContext _context;
		private readonly IDistributedCache _cache;
		private readonly IActivityLogService _activityLogService;
		private const int CacheSeconds = 3600;
		private readonly IRepository<UserRole> _userRoleRepo;
		private readonly ICurrentUserService _currentUserService;
		public UserService(IRepository<User> repo,
						   AppDbContext context,
						   IDistributedCache cache,
						   IActivityLogService activityLogService,
						   IRepository<UserRole> userRoleRepo,
						   ICurrentUserService currentUserService)
		{
			_repo = repo;
			_context = context;
			_cache = cache;
			_activityLogService = activityLogService;
			_userRoleRepo = userRoleRepo;
			_currentUserService = currentUserService;
		}

		public async Task<User?> GetAsync(int id)
		{
			if(!await HasPermisionsAdmin())
			{
				throw new UnauthorizedAccessException("Forbidden");
			}
			var cacheKey = $"user:{id}";
			var cached = await _cache.GetStringAsync(cacheKey);
			User? user;

			if (!string.IsNullOrEmpty(cached))
			{
				user = JsonSerializer.Deserialize<User>(cached);
			}
			else
			{
				user = _repo.Get(true, x => x.Id == id);
				if (user == null)
					return null;

				var json = JsonSerializer.Serialize(user);
				var options = new DistributedCacheEntryOptions
				{
					AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(CacheSeconds)
				};
				await _cache.SetStringAsync(cacheKey, json, options);
			}

			// remove sensitive data before returning
			if (user != null)
				user.PasswordHash = string.Empty;

			await _activityLogService.LogAsync(null, "GetUser", "User", id.ToString(), $"Fetched user {user?.Username}");

			return user;
		}

		public async Task<int> SaveAsync(UserSaveRequest request)
		{
			if (request == null)
				throw new ArgumentNullException(nameof(request));

			await using var transaction = await _context.Database.BeginTransactionAsync();

			try
			{
				User user;
				var now = DateTime.UtcNow;

				if (request.Id > 0)
				{
					user = _repo.Get(false, x => x.Id == request.Id)
						?? throw new KeyNotFoundException("User not found");

					user.Email = request.Email;
					user.FullName = request.FullName;
					user.Phone = request.Phone;
					user.Status = request.Status;
					user.UpdatedAt = now;

					if (!string.IsNullOrEmpty(request.Password))
					{
						user.PasswordHash = ComputeSha256Hash(request.Password);
					}

					_repo.Update(user);
				}
				else
				{
					var exists = _repo.Get(false, x =>
						(x.Username == request.Username)
						&& x.Id != request.Id
					);

					if (exists != null)
					{
						throw new Exception("Username đã tồn tại");
					}
					user = new User
					{
						Username = request.Username!,
						Email = request.Email,
						FullName = request.FullName,
						Phone = request.Phone,
						Status = request.Status,
						CreatedAt = now,
						PasswordHash = string.IsNullOrEmpty(request.Password)
							? string.Empty
							: ComputeSha256Hash(request.Password)
					};

					_repo.Create(user);
				}

				

				// 👉 Insert user_role (chạy sau khi đã có user.Id)
				var existingRoles = _userRoleRepo.Get(false, x => x.UserId == user.Id /*&& x.RoleName == request.RoleName*/);
				if (existingRoles == null && request.RoleName != null)
				{
					_userRoleRepo.Create(new UserRole
					{
						UserId = user.Id,
						RoleName = request.RoleName ?? "User",
						CreatedAt = now
					});

					//await _context.SaveChangesAsync();
				}else if(existingRoles!= null && request.RoleName != null)
				{
					existingRoles.RoleName = request.RoleName;
					_userRoleRepo.Update(existingRoles);
				}
				await _context.SaveChangesAsync();

				await transaction.CommitAsync();

				// 👉 xử lý ngoài transaction
				await _cache.RemoveAsync($"user:{user.Id}");
				await _activityLogService.LogAsync(
					null,
					request.Id > 0 ? "UpdateUser" : "CreateUser",
					"User",
					user.Id.ToString(),
					$"{(request.Id > 0 ? "Updated" : "Created")} user {user.Username}"
				);

				return user.Id;
			}
			catch
			{
				await transaction.RollbackAsync();
				throw;
			}
		}

		public async Task DeleteAsync(int id)
		{
			await using var transaction = await _context.Database.BeginTransactionAsync();

			try
			{
				var user = _repo.Get(false, x => x.Id == id)
					?? throw new KeyNotFoundException("User not found");

				// 👉 Xóa user_role trước (tránh FK constraint)
				var roles = _userRoleRepo.Gets(false, x => x.UserId == id).ToList();
				if (roles.Any())
				{
					foreach (var role in roles)
					{
						_userRoleRepo.Delete(role);
					}
				}

				_repo.Delete(user);

				await _context.SaveChangesAsync();
				await transaction.CommitAsync();

				// 👉 ngoài transaction
				await _cache.RemoveAsync($"user:{id}");
				await _activityLogService.LogAsync(
					null,
					"DeleteUser",
					"User",
					id.ToString(),
					$"Deleted user {user.Username}"
				);
			}
			catch
			{
				await transaction.RollbackAsync();
				throw;
			}
		}

		private static string ComputeSha256Hash(string rawData)
		{
			using var sha256 = System.Security.Cryptography.SHA256.Create();
			var bytes = System.Text.Encoding.UTF8.GetBytes(rawData);
			var hashBytes = sha256.ComputeHash(bytes);
			var sb = new System.Text.StringBuilder();
			foreach (var b in hashBytes)
				sb.Append(b.ToString("x2"));

			return sb.ToString();
		}

		public async Task<UserRespone> GetCurrentUser()
		{
			var userId = _currentUserService.UserId;
			// remove sensitive data before returning
			var user = await GetAsync(userId!.Value);
			var userRoles = _userRoleRepo.Gets(false, x => x.UserId == userId.Value).Select(x => x.RoleName).ToList();
			var response = new UserRespone
			{
				Id = user!.Id,
				Username = user.Username,
				Email = user.Email,
				FullName = user.FullName,
				Phone = user.Phone,
				Status = user.Status,
				RoleNames = userRoles
			};
			return response;
		}

		public async Task<bool> HasPermisionsAdmin()
		{
			var userId = _currentUserService.UserId;
			if (userId == null)
				return false;

			var userRoles = _userRoleRepo.Gets(true, x => x.UserId == userId.Value)
				.Select(x => x.RoleName)
				.ToList();

			return userRoles.Contains("SuperAdmin")
				|| userRoles.Contains("Manager");
		}
	}
}