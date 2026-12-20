using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Auth;
using NineKgTools.Core.Services.Configs;
using Serilog;

namespace NineKgTools.Auth;

/// <summary>
/// 认证服务，处理用户登录验证和密码管理
/// </summary>
public sealed class AuthService(MediaDbContext dbContext, IPasswordHasher<User> hasher, ConfigStore store)
{
    public const int MinPasswordLength = 8;

    /// <summary>登录 Cookie 里记录会话标记的声明。</summary>
    public const string SessionStampClaim = "ninekg:stamp";

    /// <summary>
    /// 随用户名和密码变化的会话标记。登录时写进 Cookie，之后每个请求核对一次：
    /// 改过密码或用户名、账号被重建之后，此前签发的 Cookie 全部失效，而不只是当前这个浏览器被登出。
    /// </summary>
    public static string SessionStamp(User user) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(user.Username + "\n" + user.PasswordHash)))[..32];

    /// <summary>Cookie 里的账号和会话标记是否仍与库中的账号一致。</summary>
    public async Task<bool> IsSessionCurrentAsync(ClaimsPrincipal principal)
    {
        var stamp = principal.FindFirstValue(SessionStampClaim);
        if (string.IsNullOrEmpty(stamp) || !int.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var id))
            return false;
        var user = await dbContext.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id);
        return user != null && stamp == SessionStamp(user);
    }

    /// <summary>
    /// 验证用户凭据
    /// </summary>
    /// <param name="username">用户名</param>
    /// <param name="password">明文密码</param>
    /// <returns>验证成功返回用户实体，失败返回 null</returns>
    public async Task<User?> ValidateCredentialsAsync(string username, string password)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
            return null;

        var user = await dbContext.Users
            .FirstOrDefaultAsync(u => u.Username.ToLower() == username.ToLower());

        if (user == null)
            return null;

        var verification = hasher.VerifyHashedPassword(user, user.PasswordHash, password);
        if (verification == PasswordVerificationResult.Failed)
            return null;

        // 更新最后登录时间
        user.LastLoginAt = DateTime.UtcNow;
        await dbContext.SaveChangesAsync();

        // 检查是否需要重新哈希密码（算法升级）
        if (verification == PasswordVerificationResult.SuccessRehashNeeded)
        {
            user.PasswordHash = hasher.HashPassword(user, password);
            user.UpdatedAt = DateTime.UtcNow;
            await dbContext.SaveChangesAsync();
            Log.Debug("已为用户 {Username} 更新密码哈希", username);
        }

        return user;
    }

    /// <summary>
    /// 获取当前用户（系统只有一个用户）
    /// </summary>
    public async Task<User?> GetCurrentUserAsync()
    {
        return await dbContext.Users.FirstOrDefaultAsync();
    }

    /// <summary>
    /// 修改用户名（需要验证原密码）
    /// </summary>
    /// <param name="currentPassword">当前密码</param>
    /// <param name="newUsername">新用户名</param>
    /// <returns>操作结果</returns>
    public async Task<(bool Success, string Message)> ChangeUsernameAsync(
        string currentPassword, string newUsername)
    {
        var user = await dbContext.Users.FirstOrDefaultAsync();
        if (user == null)
            return (false, "用户不存在");

        // 验证原密码
        if (hasher.VerifyHashedPassword(user, user.PasswordHash, currentPassword) == PasswordVerificationResult.Failed)
            return (false, "原密码错误");

        // 检查新用户名格式
        if (string.IsNullOrWhiteSpace(newUsername) || newUsername.Length < 2 || newUsername.Length > 50)
            return (false, "用户名长度必须在 2-50 个字符之间");

        // 检查新用户名是否已存在
        if (await dbContext.Users.AnyAsync(u => u.Username.ToLower() == newUsername.ToLower() && u.Id != user.Id))
            return (false, "用户名已存在");

        user.Username = newUsername;
        user.UpdatedAt = DateTime.UtcNow;
        await dbContext.SaveChangesAsync();

        Log.Information("用户名已修改为: {Username}", newUsername);
        return (true, "用户名修改成功");
    }

    /// <summary>
    /// 修改密码（需要验证原密码）
    /// </summary>
    /// <param name="currentPassword">当前密码</param>
    /// <param name="newPassword">新密码</param>
    /// <returns>操作结果</returns>
    public async Task<(bool Success, string Message)> ChangePasswordAsync(
        string currentPassword, string newPassword)
    {
        var user = await dbContext.Users.FirstOrDefaultAsync();
        if (user == null)
            return (false, "用户不存在");

        // 验证原密码
        if (hasher.VerifyHashedPassword(user, user.PasswordHash, currentPassword) == PasswordVerificationResult.Failed)
            return (false, "原密码错误");

        // 检查新密码格式
        if (string.IsNullOrWhiteSpace(newPassword) || newPassword.Length < MinPasswordLength)
            return (false, $"新密码长度至少为 {MinPasswordLength} 个字符");

        // 更新密码
        user.PasswordHash = hasher.HashPassword(user, newPassword);
        user.UpdatedAt = DateTime.UtcNow;
        await dbContext.SaveChangesAsync();

        // 首次启动生成的初始密码已失效，不再留在配置目录
        try { File.Delete(UserInitializationService.InitialPasswordPath(store)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning("初始密码文件未能删除，请手动清理 ({Reason})", ex.GetType().Name);
        }

        Log.Information("用户 {Username} 的密码已修改", user.Username);
        return (true, "密码修改成功");
    }
}
