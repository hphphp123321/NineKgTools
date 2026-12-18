using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Auth;
using NineKgTools.Core.Services.Configs;
using Serilog;

namespace NineKgTools.Auth;

/// <summary>
/// 用户初始化服务，负责在应用启动时初始化默认用户
/// </summary>
public sealed class UserInitializationService(MediaDbContext dbContext, IPasswordHasher<User> hasher, ConfigStore store)
{
    // 环境变量名称
    private const string EnvUser = "NT_USER";
    private const string EnvPassword = "NT_PASSWORD";

    private const string DefaultUsername = "admin";

    /// <summary>未指定密码时生成的初始密码保存在配置目录，修改密码后删除。</summary>
    internal static string InitialPasswordPath(ConfigStore store) =>
        Path.Combine(Path.GetDirectoryName(store.ConfigPath)!, "initial-admin-password.txt");

    /// <summary>
    /// 初始化默认用户（如果数据库中没有用户）
    /// </summary>
    public async Task InitializeDefaultUserAsync()
    {
        // 检查是否已有用户
        if (await dbContext.Users.AnyAsync())
        {
            Log.Debug("数据库中已存在用户，跳过初始化");
            return;
        }

        var username = Environment.GetEnvironmentVariable(EnvUser);
        var password = Environment.GetEnvironmentVariable(EnvPassword);
        if (string.IsNullOrWhiteSpace(username)) username = DefaultUsername;

        // 不再使用人人皆知的默认口令。没有指定密码时生成一个，只写入配置目录，不进日志。
        var generated = string.IsNullOrWhiteSpace(password);
        string? path = null;
        if (generated)
        {
            password = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
            // 先把密码写下来，再创建账号。顺序反过来的话，一旦写文件失败（目录只读、磁盘已满），
            // 库里就留下一个谁也不知道密码的账号，下次启动也不会再生成。
            path = InitialPasswordPath(store);
            try
            {
                var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                await using var writer = new StreamWriter(path, options);
                await writer.WriteLineAsync(password);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new IOException(
                    $"无法写入初始密码文件 {Path.GetFullPath(path)}，尚未创建账号。请让配置目录可写，或设置环境变量 {EnvPassword} 后重新启动。", ex);
            }
        }

        var user = new User
        {
            Username = username,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        user.PasswordHash = hasher.HashPassword(user, password!);

        try
        {
            dbContext.Users.Add(user);
            await dbContext.SaveChangesAsync();
        }
        catch when (path != null)
        {
            // 账号没建成，这份密码不对应任何账号，不能留着误导人。
            try { File.Delete(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }

        if (!generated)
        {
            Log.Information("已按环境变量 {EnvUser}/{EnvPassword} 创建初始用户: {Username}", EnvUser, EnvPassword, username);
            return;
        }

        Log.Warning("未设置 {EnvPassword}，已为初始用户 {Username} 生成随机密码并写入 {Path}。请登录后在设置页修改密码",
            EnvPassword, username, Path.GetFullPath(path!));
    }
}
