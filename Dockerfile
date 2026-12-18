# NineKgTools.Web，目标平台为 linux/amd64。默认不包含 Chromium。
# docker build -t ninekg-tools:dev .
# 首次部署与挂载权限见 docs/operations/deployment.md。

# ---------- Stage 1: build ----------
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY ["Directory.Build.props", "global.json", "./"]
COPY ["NineKgTools.Core/NineKgTools.Core.csproj", "NineKgTools.Core/"]
COPY ["NineKgTools.Web/NineKgTools.Web.csproj",   "NineKgTools.Web/"]

RUN dotnet restore "NineKgTools.Web/NineKgTools.Web.csproj" \
    --runtime linux-x64 \
    /p:PublishReadyToRun=true

# 只有这两个模板会嵌入 Core。运行时不依赖挂载目录中的模板文件。
COPY Config/config.example.yaml Config/tags.yaml ./Config/
COPY NineKgTools.Core/ NineKgTools.Core/
COPY NineKgTools.Web/  NineKgTools.Web/

# Publish（self-contained=false，依赖 runtime 镜像里的 .NET）
RUN dotnet publish "NineKgTools.Web/NineKgTools.Web.csproj" \
    --configuration Release \
    --runtime linux-x64 \
    --no-restore \
    --no-self-contained \
    -o /app/publish \
    /p:UseAppHost=false \
    /p:PublishReadyToRun=true \
 && chmod -R a+rX /app/publish

# ---------- Stage 2: runtime ----------
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

# 装 curl（供 healthcheck / 运维诊断用，~5MB 增量）
# SkiaSharp 的 Linux 原生库动态链接 libfontconfig。
RUN apt-get update \
 && apt-get install -y --no-install-recommends curl tzdata ca-certificates libfontconfig1 \
 && rm -rf /var/lib/apt/lists/*

# 保留现有挂载目录的 UID/GID，程序文件归 root，只有数据目录归运行用户。
RUN groupadd --system --gid 1001 appuser \
 && useradd --uid 1001 --gid 1001 --create-home --shell /bin/false appuser \
 && install -d -o appuser -g appuser Database Logs Config .cache media

COPY --from=build /app/publish ./

USER appuser

# 容器内默认时区（可被环境变量 TZ 覆盖）
ENV TZ=Asia/Shanghai \
    ASPNETCORE_ENVIRONMENT=Production \
    DOTNET_RUNNING_IN_CONTAINER=true \
    DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=false \
    DOTNET_NOLOGO=true \
    NINEKG_RESET_DB=false

EXPOSE 23333

HEALTHCHECK --interval=30s --timeout=5s --start-period=30s --retries=3 \
    CMD curl --fail --silent --show-error http://127.0.0.1:23333/healthz -o /dev/null || exit 1

ENTRYPOINT ["dotnet", "NineKgTools.Web.dll"]
