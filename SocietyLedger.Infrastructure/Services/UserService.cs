using Microsoft.EntityFrameworkCore;
using SocietyLedger.Infrastructure.Services.Common;
using Microsoft.Extensions.Logging;
using SocietyLedger.Application.DTOs;
using SocietyLedger.Application.DTOs.Auth;
using SocietyLedger.Application.DTOs.User;
using SocietyLedger.Application.Interfaces.Repositories;
using SocietyLedger.Application.Interfaces.Services;
using SocietyLedger.Domain.Constants;
using SocietyLedger.Domain.Entities;
using SocietyLedger.Domain.Exceptions;
using SocietyLedger.Infrastructure.Persistence.Contexts;
using SocietyLedger.Infrastructure.Persistence.Extensions;

namespace SocietyLedger.Infrastructure.Services
{
    public class UserService : IUserService
    {
        private readonly IUserRepository _userRepo;
        private readonly IRoleRepository _roleRepo;
        private readonly PasswordHasher _hasher;
        private readonly ILogger<UserService> _logger;
        private readonly AppDbContext _db;
        private readonly IUserContext _userContext;

        public UserService(
            IUserRepository userRepo,
            IRoleRepository roleRepo,
            PasswordHasher hasher,
            ILogger<UserService> logger,
            AppDbContext db,
            IUserContext userContext)
        {
            _userRepo = userRepo;
            _roleRepo = roleRepo;
            _hasher = hasher;
            _logger = logger;
            _db = db;
            _userContext = userContext;
        }

        /// <summary>
        /// Returns user details by ID.
        /// </summary>
        public async Task<UserResponseDto?> GetUserByIdAsync(long userId)
        {
            var user = await GetActiveUserAsync(userId);
            if (user == null)
                return null;
            var role = await _roleRepo.GetByIdAsync(user.RoleId);
            return new UserResponseDto(
                PublicId: user.PublicId,
                Name: user.Name,
                Email: user.Email,
                Mobile: user.Mobile,
                RoleDisplayName: role?.DisplayName ?? string.Empty,
                IsActive: user.IsActive,
                ForcePasswordChange: user.ForcePasswordChange,
                LastLogin: user.LastLogin,
                CreatedAt: user.CreatedAt,
                UpdatedAt: user.UpdatedAt,
                SocietyPublicId: user.SocietyPublicId,
                Role: role?.Code,
                Roles: role != null
                    ? new[] { new RoleDto { Id = role.Id, Code = role.Code, DisplayName = role.DisplayName } }
                    : null
            );
        }

        /// <summary>
        /// Updates user profile (self-service, only mobile allowed).
        /// </summary>
        public async Task<ProfileResponse> UpdateProfileAsync(long userId, UpdateProfileRequest request)
        {
            if (request == null)
                throw new ArgumentNullException(nameof(request));

            var user = await _userRepo.GetByIdAsync(userId);
            if (user == null || !user.IsActive)
                throw new NotFoundException("User", userId.ToString());

            // Partial update: only apply fields that were provided
            if (request.Mobile != null)
            {
                var normalizedMobile = NormalizeMobile(request.Mobile);
                if (string.IsNullOrEmpty(normalizedMobile))
                    throw new ValidationException("Mobile must be a valid 10-digit number.");

                // Check uniqueness within the same society
                if (!AreSameMobile(user.Mobile, normalizedMobile))
                {
                    var conflict = await _userRepo.GetByMobileAndSocietyAsync(normalizedMobile, user.SocietyId);
                    if (conflict != null)
                        throw new DuplicateException("user", "mobile number");
                }
                user.Mobile = normalizedMobile;
            }

            user.UpdatedAt = DateTime.UtcNow;
            await _userRepo.UpdateAsync(user);
            await _userRepo.SaveChangesAsync();

            _logger.LogInformation("User {UserId} updated own profile", userId);

            var role = await _roleRepo.GetByIdAsync(user.RoleId);
            return new ProfileResponse
            {
                PublicId      = user.PublicId,
                Name          = user.Name,
                Email         = user.Email,
                Mobile        = user.Mobile,
                Role          = role?.Code,
                RoleDisplayName = role?.DisplayName
            };
        }

        // Helper: Get user by ID and check active
        private async Task<User?> GetActiveUserAsync(long userId)
        {
            var user = await _userRepo.GetByIdAsync(userId);
            if (user == null || !user.IsActive)
                return null;
            return user;
        }

        // Helper: Check admin
        private static bool IsAdmin(User user) => user.Role?.Code == RoleCodes.SocietyAdmin;

        // Helper: Validate admin user and return or throw
        private async Task<User> ValidateAdminUserAsync(long authUserId, string operation)
        {
            var authUser = await GetActiveUserAsync(authUserId);
            if (authUser == null)
            {
                _logger.LogWarning("Unauthorized {Operation} request - invalid user ID {UserId}", operation, authUserId);
                throw new AuthenticationException("Invalid or missing authentication token");
            }
            if (!IsAdmin(authUser))
            {
                _logger.LogWarning("User {UserId} attempted {Operation} without admin role", authUserId, operation);
                throw new AuthorizationException("Insufficient permissions");
            }
            return authUser;
        }

        /// <summary>
        /// Returns all users for admin in the same society.
        /// </summary>
        public async Task<List<UserResponseDto>> GetUsersForAdminAsync(long authUserId)
        {
            var authUser = await ValidateAdminUserAsync(authUserId, "user list");
            var users = await GetBySocietyAsync(authUser.SocietyId);
            return users.ToList();
        }

        /// <summary>
        /// Returns user by public ID for admin.
        /// </summary>
        public async Task<UserResponseDto> GetUserByPublicIdForAdminAsync(Guid publicId, long authUserId)
        {
            var authUser = await ValidateAdminUserAsync(authUserId, "user get");
            var user = await GetByPublicIdAsync(publicId, authUser.SocietyId);
            if (user == null)
            {
                _logger.LogWarning("User {PublicId} not found in society {SocietyId}", publicId, authUser.SocietyId);
                throw new NotFoundException("User", publicId.ToString());
            }
            return user;
        }

        /// <summary>
        /// Creates a user for admin.
        /// </summary>
        public async Task<CreateUserResponseDto> CreateUserForAdminAsync(CreateUserDto dto, long authUserId)
        {
            var authUser = await ValidateAdminUserAsync(authUserId, "user create");
            var created = await CreateAsync(dto, authUser.SocietyId);
            _logger.LogInformation("User {Email} created in society {SocietyId} by {UserId}", dto.Email, authUser.SocietyId, authUserId);
            return created;
        }

        /// <summary>
        /// Updates a user for admin.
        /// </summary>
        public async Task<UserResponseDto> UpdateUserForAdminAsync(UpdateUserDto dto, long authUserId)
        {
            var authUser = await ValidateAdminUserAsync(authUserId, "user update");
            var updated = await UpdateAsync(dto, authUser.SocietyId);
            _logger.LogInformation("User {PublicId} updated in society {SocietyId} by {UserId}", dto.PublicId, authUser.SocietyId, authUserId);
            return updated;
        }

        /// <summary>
        /// Deletes a user for admin.
        /// </summary>
        public async Task<bool> DeleteUserForAdminAsync(Guid publicId, long authUserId)
        {
            var authUser = await ValidateAdminUserAsync(authUserId, "user delete");
            await DeleteByPublicIdAsync(publicId, authUser.SocietyId);
            _logger.LogInformation("User {PublicId} soft deleted in society {SocietyId} by {UserId}", publicId, authUser.SocietyId, authUserId);
            return true;
        }

        /// <summary>
        /// Returns all users for a society.
        /// </summary>
        public async Task<IEnumerable<UserResponseDto>> GetBySocietyAsync(long societyId)
        {
            var users = await _userRepo.GetBySocietyIdAsync(societyId);
            var roleIds = users.Select(u => u.RoleId).Distinct().ToList();
            
            // Fetch all roles in a single query to avoid N+1 problem
            var roles = await _roleRepo.GetByIdsAsync(roleIds);
            var roleDict = roles.ToDictionary(r => r.Id, r => r);
            
            return users.Select(user => {
                roleDict.TryGetValue(user.RoleId, out var role);
                return new UserResponseDto(
                    PublicId: user.PublicId,
                    Name: user.Name,
                    Email: user.Email,
                    Mobile: user.Mobile,
                    RoleDisplayName: role?.DisplayName ?? string.Empty,
                    IsActive: user.IsActive,
                    ForcePasswordChange: user.ForcePasswordChange,
                    LastLogin: user.LastLogin,
                    CreatedAt: user.CreatedAt,
                    UpdatedAt: user.UpdatedAt,
                    SocietyPublicId: user.SocietyPublicId,
                    Role: role?.Code,
                    Roles: role != null
                        ? new[] { new RoleDto { Id = role.Id, Code = role.Code, DisplayName = role.DisplayName } }
                        : null
                );
            });
        }

        /// <summary>
        /// Returns user by public ID for a society.
        /// </summary>
        public async Task<UserResponseDto> GetByPublicIdAsync(Guid publicId, long societyId)
        {
            var user = await _userRepo.GetByPublicIdAsync(publicId, societyId);
            if (user == null)
                throw new NotFoundException("User", publicId.ToString());
            var role = await _roleRepo.GetByIdAsync(user.RoleId);
            return new UserResponseDto(
                PublicId: user.PublicId,
                Name: user.Name,
                Email: user.Email,
                Mobile: user.Mobile,
                RoleDisplayName: role?.DisplayName ?? string.Empty,
                IsActive: user.IsActive,
                ForcePasswordChange: user.ForcePasswordChange,
                LastLogin: user.LastLogin,
                CreatedAt: user.CreatedAt,
                UpdatedAt: user.UpdatedAt,
                SocietyPublicId: user.SocietyPublicId,
                Role: role?.Code,
                Roles: role != null
                    ? new[] { new RoleDto { Id = role.Id, Code = role.Code, DisplayName = role.DisplayName } }
                    : null
            );
        }

        /// <summary>
        /// Creates a user for a society.
        /// </summary>
        public async Task<CreateUserResponseDto> CreateAsync(CreateUserDto dto, long societyId)
        {
            if (dto == null)
                throw new ArgumentNullException(nameof(dto));

            if (string.IsNullOrWhiteSpace(dto.Password))
                throw new ValidationException("Password is required.");


            // Check for duplicate email in the same society
            if (!string.IsNullOrWhiteSpace(dto.Email))
            {
                var existingEmail = await _userRepo.GetByEmailAndSocietyAsync(dto.Email, societyId);
                if (existingEmail != null)
                    throw new DuplicateException("user", "email");
            }

            // Login asks only for the email or username, so each must belong to one person in the whole app.
            if (!string.IsNullOrWhiteSpace(dto.Email) && await _userRepo.GetByUsernameOrEmailAsync(dto.Email) != null)
                throw new DuplicateException("user", "email");
            if (!string.IsNullOrWhiteSpace(dto.Username) && await _userRepo.GetByUsernameOrEmailAsync(dto.Username) != null)
                throw new DuplicateException("user", "username");

            // Check for duplicate username in the same society
            if (!string.IsNullOrWhiteSpace(dto.Username))
            {
                var existingUsername = await _userRepo.GetByUsernameAndSocietyAsync(dto.Username, societyId);
                if (existingUsername != null)
                    throw new DuplicateException("user", "username");
            }

            if (!string.IsNullOrEmpty(dto.Mobile))
            {
                var existingMobile = await _userRepo.GetByMobileAndSocietyAsync(dto.Mobile, societyId);
                if (existingMobile != null)
                    throw new DuplicateException("user", "mobile number");
            }

            var role = await _roleRepo.GetByCodeAsync(dto.RoleCode);
            if (role == null)
                throw new InvalidOperationException($"Role with code '{dto.RoleCode}' not found.");

            // Hash the admin-provided password
            var passwordHash = _hasher.Hash(dto.Password);
            var user = new User
            {
                PublicId = Guid.NewGuid(),
                Name = dto.Name,
                Email = dto.Email,
                Username = dto.Username,
                Mobile = dto.Mobile,
                RoleId = role.Id,
                SocietyId = societyId,
                PasswordHash = passwordHash,
                IsActive = true,
                ForcePasswordChange = true,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };

            await _userRepo.AddAsync(user);
            await _userRepo.SaveChangesAsync();

            _logger.LogInformation("User {Email} created in society {SocietyId}", user.Email, societyId);

            return new CreateUserResponseDto(
                PublicId: user.PublicId,
                Email: user.Email ?? string.Empty,
                Username: user.Username ?? string.Empty,
                Message: "User created successfully"
            );
        }

        /// <summary>
        /// Updates user details for a society.
        /// </summary>
        public async Task<UserResponseDto> UpdateAsync(UpdateUserDto dto, long societyId)
        {
            if (dto == null)
                throw new ArgumentNullException(nameof(dto));

            var user = await _userRepo.GetByPublicIdAsync(dto.PublicId, societyId);

            if (user == null)
                throw new NotFoundException("User", dto.PublicId.ToString());

            var normalizedName = dto.Name?.Trim() ?? string.Empty;
            var normalizedEmail = NormalizeEmail(dto.Email);
            var normalizedMobile = NormalizeMobile(dto.Mobile);

            if (string.IsNullOrWhiteSpace(normalizedEmail))
                throw new ValidationException("Email is required.");

            // Check if new email conflicts with another user in the same society
            if (!AreSameEmail(user.Email, normalizedEmail))
            {
                var conflictingUser = await _userRepo.GetByEmailAndSocietyAsync(normalizedEmail, societyId)
                    ?? await _userRepo.GetByUsernameOrEmailAsync(normalizedEmail);
                if (conflictingUser != null)
                    throw new DuplicateException("user", "email");
            }

            // Check if new mobile conflicts with another user in the same society
            if (!AreSameMobile(user.Mobile, normalizedMobile) && !string.IsNullOrEmpty(normalizedMobile))
            {
                var conflictingUser = await _userRepo.GetByMobileAndSocietyAsync(normalizedMobile, societyId);
                if (conflictingUser != null)
                    throw new DuplicateException("user", "mobile number");
            }

            // Verify role exists and is valid
            var role = await _roleRepo.GetByCodeAsync(dto.RoleCode);
            if (role == null)
                throw new ValidationException($"Invalid role code '{dto.RoleCode}'. Must be 'society_admin' or 'viewer'.");

            if (role.Code != RoleCodes.SocietyAdmin && await IsOnlyAdminAsync(user.PublicId, societyId))
                throw new ConflictException("This is the only admin. Make another member an admin first.");

            // Update user
            user.Name = normalizedName;
            user.Email = normalizedEmail;
            user.Mobile = normalizedMobile;
            user.RoleId = role.Id;
            user.UpdatedAt = DateTime.UtcNow;

            try
            {
                await _userRepo.UpdateAsync(user);
                await _userRepo.SaveChangesAsync();
                _userContext.Forget(user.Id);
            }
            catch (DbUpdateException ex) when (ex.IsUniqueConstraintViolation())
            {
                _logger.LogWarning(ex, "Concurrent duplicate user update blocked for society {SocietyId}", societyId);
                throw new DuplicateException("user", "email/username/mobile");
            }

            _logger.LogInformation("User {PublicId} updated in society {SocietyId}", dto.PublicId, societyId);

            return new UserResponseDto(
                PublicId: user.PublicId,
                Name: user.Name,
                Email: user.Email,
                Mobile: user.Mobile,
                RoleDisplayName: role.DisplayName,
                IsActive: user.IsActive,
                ForcePasswordChange: user.ForcePasswordChange,
                LastLogin: user.LastLogin,
                CreatedAt: user.CreatedAt,
                UpdatedAt: user.UpdatedAt,
                SocietyPublicId: user.SocietyPublicId,
                Role: role.Code,
                Roles: new[] { new RoleDto { Id = role.Id, Code = role.Code, DisplayName = role.DisplayName } }
            );
        }

        /// <summary>
        /// Soft deletes a user (sets is_deleted = true).
        /// </summary>
        public async Task DeleteByPublicIdAsync(Guid publicId, long societyId)
        {
            var user = await _userRepo.GetByPublicIdAsync(publicId, societyId);

            if (user == null)
                throw new NotFoundException("User", publicId.ToString());

            if (await IsOnlyAdminAsync(publicId, societyId))
                throw new ConflictException(
                    "Cannot delete the only admin user in the society. " +
                    "Assign another user as admin first.");

            var deleted = await _userRepo.SoftDeleteByPublicIdAsync(publicId, societyId);
            if (deleted)
            {
                await _userRepo.SaveChangesAsync();
                _userContext.Forget(user.Id);
                _logger.LogInformation("User {PublicId} soft deleted in society {SocietyId}", publicId, societyId);
            }
        }

        /// <summary>True when removing this person's admin role would leave the society without an admin.</summary>
        private async Task<bool> IsOnlyAdminAsync(Guid publicId, long societyId)
        {
            var admins = await _db.users
                .Where(u => u.society_id == societyId && !u.is_deleted && u.is_active
                         && u.role != null && u.role.code == RoleCodes.SocietyAdmin)
                .Select(u => u.public_id)
                .ToListAsync();
            return admins.Count == 1 && admins[0] == publicId;
        }

        private static string? NormalizeEmail(string? email)
            => string.IsNullOrWhiteSpace(email) ? null : email.Trim().ToLowerInvariant();

        private static string? NormalizeUsername(string? username)
            => string.IsNullOrWhiteSpace(username) ? null : username.Trim().ToLowerInvariant();

        private static string? NormalizeMobile(string? mobile)
        {
            if (string.IsNullOrWhiteSpace(mobile))
                return null;

            return MobileNumber.Clean(mobile);
        }

        private static bool AreSameEmail(string? left, string? right)
            => string.Equals(NormalizeEmail(left), NormalizeEmail(right), StringComparison.Ordinal);

        private static bool AreSameMobile(string? left, string? right)
            => string.Equals(NormalizeMobile(left), NormalizeMobile(right), StringComparison.Ordinal);

    }
}
