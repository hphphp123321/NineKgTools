using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NineKgTools.Core.DbContexts.Migrations
{
    /// <inheritdoc />
    public partial class V0_2_2_InitialCreate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Categories",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Name = table.Column<string>(type: "TEXT", nullable: false),
                    TopCategory = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Categories", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Favorites",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Name = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Favorites", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "TopTags",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Name = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TopTags", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Users",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Username = table.Column<string>(type: "TEXT", maxLength: 50, nullable: false),
                    PasswordHash = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    LastLoginAt = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Users", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Tags",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Name = table.Column<string>(type: "TEXT", nullable: false),
                    Description = table.Column<string>(type: "TEXT", nullable: true),
                    TopTagId = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Tags", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Tags_TopTags_TopTagId",
                        column: x => x.TopTagId,
                        principalTable: "TopTags",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "TagMappings",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    SourceName = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    TargetTagId = table.Column<int>(type: "INTEGER", nullable: true),
                    IsActive = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    Priority = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 100),
                    Description = table.Column<string>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false, defaultValueSql: "datetime('now')"),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    HitCount = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    LastHitAt = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TagMappings", x => x.Id);
                    table.ForeignKey(
                        name: "FK_TagMappings_Tags_TargetTagId",
                        column: x => x.TargetTagId,
                        principalTable: "Tags",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "AudioAuthor",
                columns: table => new
                {
                    AudioMediaId = table.Column<int>(type: "INTEGER", nullable: false),
                    AuthorId = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AudioAuthor", x => new { x.AudioMediaId, x.AuthorId });
                });

            migrationBuilder.CreateTable(
                name: "AudioIllustrator",
                columns: table => new
                {
                    AudioMediaId = table.Column<int>(type: "INTEGER", nullable: false),
                    IllustratorId = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AudioIllustrator", x => new { x.AudioMediaId, x.IllustratorId });
                });

            migrationBuilder.CreateTable(
                name: "AudioMusician",
                columns: table => new
                {
                    AudioMediaId = table.Column<int>(type: "INTEGER", nullable: false),
                    MusicianId = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AudioMusician", x => new { x.AudioMediaId, x.MusicianId });
                });

            migrationBuilder.CreateTable(
                name: "Audios",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Audios", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "AudioScreenWriter",
                columns: table => new
                {
                    AudioMediaId = table.Column<int>(type: "INTEGER", nullable: false),
                    ScreenWriterId = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AudioScreenWriter", x => new { x.AudioMediaId, x.ScreenWriterId });
                    table.ForeignKey(
                        name: "FK_AudioScreenWriter_Audios_AudioMediaId",
                        column: x => x.AudioMediaId,
                        principalTable: "Audios",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "AudioVoiceActor",
                columns: table => new
                {
                    AudioMediaId = table.Column<int>(type: "INTEGER", nullable: false),
                    VoiceActorId = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AudioVoiceActor", x => new { x.AudioMediaId, x.VoiceActorId });
                    table.ForeignKey(
                        name: "FK_AudioVoiceActor_Audios_AudioMediaId",
                        column: x => x.AudioMediaId,
                        principalTable: "Audios",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "Circles",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Name = table.Column<string>(type: "TEXT", nullable: false),
                    AliasNames = table.Column<string>(type: "TEXT", nullable: false),
                    AvatarId = table.Column<int>(type: "INTEGER", nullable: true),
                    Description = table.Column<string>(type: "TEXT", nullable: true),
                    DescriptionTranslated = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Circles", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Creators",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Name = table.Column<string>(type: "TEXT", nullable: false),
                    AvatarId = table.Column<int>(type: "INTEGER", nullable: true),
                    Types = table.Column<string>(type: "TEXT", nullable: false),
                    AliasNames = table.Column<string>(type: "TEXT", nullable: false),
                    Description = table.Column<string>(type: "TEXT", nullable: true),
                    DescriptionTranslated = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Creators", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "GameAuthor",
                columns: table => new
                {
                    AuthorId = table.Column<int>(type: "INTEGER", nullable: false),
                    GameMediaId = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GameAuthor", x => new { x.AuthorId, x.GameMediaId });
                    table.ForeignKey(
                        name: "FK_GameAuthor_Creators_AuthorId",
                        column: x => x.AuthorId,
                        principalTable: "Creators",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "GameIllustrator",
                columns: table => new
                {
                    GameMediaId = table.Column<int>(type: "INTEGER", nullable: false),
                    IllustratorId = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GameIllustrator", x => new { x.GameMediaId, x.IllustratorId });
                    table.ForeignKey(
                        name: "FK_GameIllustrator_Creators_IllustratorId",
                        column: x => x.IllustratorId,
                        principalTable: "Creators",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "GameMusician",
                columns: table => new
                {
                    GameMediaId = table.Column<int>(type: "INTEGER", nullable: false),
                    MusicianId = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GameMusician", x => new { x.GameMediaId, x.MusicianId });
                    table.ForeignKey(
                        name: "FK_GameMusician_Creators_MusicianId",
                        column: x => x.MusicianId,
                        principalTable: "Creators",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "Games",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Platforms = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Games", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "GameScreenWriter",
                columns: table => new
                {
                    GameMediaId = table.Column<int>(type: "INTEGER", nullable: false),
                    ScreenWriterId = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GameScreenWriter", x => new { x.GameMediaId, x.ScreenWriterId });
                    table.ForeignKey(
                        name: "FK_GameScreenWriter_Creators_ScreenWriterId",
                        column: x => x.ScreenWriterId,
                        principalTable: "Creators",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_GameScreenWriter_Games_GameMediaId",
                        column: x => x.GameMediaId,
                        principalTable: "Games",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "GameVoiceActor",
                columns: table => new
                {
                    GameMediaId = table.Column<int>(type: "INTEGER", nullable: false),
                    VoiceActorId = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GameVoiceActor", x => new { x.GameMediaId, x.VoiceActorId });
                    table.ForeignKey(
                        name: "FK_GameVoiceActor_Creators_VoiceActorId",
                        column: x => x.VoiceActorId,
                        principalTable: "Creators",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_GameVoiceActor_Games_GameMediaId",
                        column: x => x.GameMediaId,
                        principalTable: "Games",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "Images",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Name = table.Column<string>(type: "TEXT", nullable: false),
                    Url = table.Column<string>(type: "TEXT", nullable: true),
                    File = table.Column<string>(type: "TEXT", nullable: true),
                    Content = table.Column<byte[]>(type: "BLOB", nullable: true),
                    Hash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    Width = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    Height = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    MediaId = table.Column<int>(type: "INTEGER", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Images", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Medias",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    CategoryId = table.Column<int>(type: "INTEGER", nullable: false),
                    Title = table.Column<string>(type: "TEXT", nullable: false),
                    CircleId = table.Column<int>(type: "INTEGER", nullable: true),
                    AliasTitles = table.Column<string>(type: "TEXT", nullable: false),
                    ReleaseDate = table.Column<DateTime>(type: "TEXT", nullable: true),
                    StoreDate = table.Column<DateTime>(type: "TEXT", nullable: true),
                    LastOpenDate = table.Column<DateTime>(type: "TEXT", nullable: true),
                    Summary = table.Column<string>(type: "TEXT", maxLength: 4096, nullable: false),
                    SummaryTranslated = table.Column<string>(type: "TEXT", nullable: true),
                    Description = table.Column<string>(type: "TEXT", nullable: false),
                    DescriptionTranslated = table.Column<string>(type: "TEXT", nullable: true),
                    Size = table.Column<long>(type: "INTEGER", nullable: false),
                    Links = table.Column<string>(type: "TEXT", nullable: false),
                    PosterId = table.Column<int>(type: "INTEGER", nullable: true),
                    Rating = table.Column<float>(type: "float", nullable: false),
                    Infos = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Medias", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Medias_Categories_CategoryId",
                        column: x => x.CategoryId,
                        principalTable: "Categories",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_Medias_Circles_CircleId",
                        column: x => x.CircleId,
                        principalTable: "Circles",
                        principalColumn: "Id");
                    table.ForeignKey(
                        name: "FK_Medias_Images_PosterId",
                        column: x => x.PosterId,
                        principalTable: "Images",
                        principalColumn: "Id");
                });

            migrationBuilder.CreateTable(
                name: "MediaCreator",
                columns: table => new
                {
                    MediaBaseId = table.Column<int>(type: "INTEGER", nullable: false),
                    CreatorId = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MediaCreator", x => new { x.MediaBaseId, x.CreatorId });
                    table.ForeignKey(
                        name: "FK_MediaCreator_Creators_CreatorId",
                        column: x => x.CreatorId,
                        principalTable: "Creators",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_MediaCreator_MediaBases_MediaBaseId",
                        column: x => x.MediaBaseId,
                        principalTable: "Medias",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "MediaFavorite",
                columns: table => new
                {
                    MediaBaseId = table.Column<int>(type: "INTEGER", nullable: false),
                    FavoriteId = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MediaFavorite", x => new { x.MediaBaseId, x.FavoriteId });
                    table.ForeignKey(
                        name: "FK_MediaFavorite_Favorites_FavoriteId",
                        column: x => x.FavoriteId,
                        principalTable: "Favorites",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_MediaFavorite_MediaBases_MediaBaseId",
                        column: x => x.MediaBaseId,
                        principalTable: "Medias",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "MediaRelationship",
                columns: table => new
                {
                    MediaBaseId = table.Column<int>(type: "INTEGER", nullable: false),
                    RelatedMediaId = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MediaRelationship", x => new { x.MediaBaseId, x.RelatedMediaId });
                    table.ForeignKey(
                        name: "FK_MediaRelationship_Medias_MediaBaseId",
                        column: x => x.MediaBaseId,
                        principalTable: "Medias",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_MediaRelationship_Medias_RelatedMediaId",
                        column: x => x.RelatedMediaId,
                        principalTable: "Medias",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "MediaSources",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    FullPath = table.Column<string>(type: "TEXT", nullable: false),
                    IsFolder = table.Column<bool>(type: "INTEGER", nullable: false),
                    PossibleTopCategory = table.Column<int>(type: "INTEGER", nullable: false),
                    EntryFilePath = table.Column<string>(type: "TEXT", nullable: true),
                    Identified = table.Column<bool>(type: "INTEGER", nullable: false),
                    InDatabase = table.Column<bool>(type: "INTEGER", nullable: false),
                    MediaBaseId = table.Column<int>(type: "INTEGER", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MediaSources", x => x.Id);
                    table.ForeignKey(
                        name: "FK_MediaSources_Medias_MediaBaseId",
                        column: x => x.MediaBaseId,
                        principalTable: "Medias",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "MediaTag",
                columns: table => new
                {
                    MediaBaseId = table.Column<int>(type: "INTEGER", nullable: false),
                    TagId = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MediaTag", x => new { x.MediaBaseId, x.TagId });
                    table.ForeignKey(
                        name: "FK_MediaTag_MediaBases_MediaBaseId",
                        column: x => x.MediaBaseId,
                        principalTable: "Medias",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_MediaTag_Tags_TagId",
                        column: x => x.TagId,
                        principalTable: "Tags",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "Pictures",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    PageNum = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Pictures", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Pictures_Medias_Id",
                        column: x => x.Id,
                        principalTable: "Medias",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "Texts",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    WordCount = table.Column<int>(type: "INTEGER", nullable: false),
                    BookNum = table.Column<int>(type: "INTEGER", nullable: false),
                    AuthorId = table.Column<int>(type: "INTEGER", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Texts", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Texts_Creators_AuthorId",
                        column: x => x.AuthorId,
                        principalTable: "Creators",
                        principalColumn: "Id");
                    table.ForeignKey(
                        name: "FK_Texts_Medias_Id",
                        column: x => x.Id,
                        principalTable: "Medias",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "Videos",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Episodes = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Videos", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Videos_Medias_Id",
                        column: x => x.Id,
                        principalTable: "Medias",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "PendingIdentifications",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    MediaSourceId = table.Column<int>(type: "INTEGER", nullable: false),
                    MediaTypeName = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    MediaBaseJson = table.Column<string>(type: "TEXT", nullable: false),
                    IdentifiedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PendingIdentifications", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PendingIdentifications_MediaSources_MediaSourceId",
                        column: x => x.MediaSourceId,
                        principalTable: "MediaSources",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "PictureActor",
                columns: table => new
                {
                    ActorId = table.Column<int>(type: "INTEGER", nullable: false),
                    PictureMediaId = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PictureActor", x => new { x.ActorId, x.PictureMediaId });
                    table.ForeignKey(
                        name: "FK_PictureActor_Creators_ActorId",
                        column: x => x.ActorId,
                        principalTable: "Creators",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_PictureActor_Pictures_PictureMediaId",
                        column: x => x.PictureMediaId,
                        principalTable: "Pictures",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "PictureAuthor",
                columns: table => new
                {
                    AuthorId = table.Column<int>(type: "INTEGER", nullable: false),
                    PictureMediaId = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PictureAuthor", x => new { x.AuthorId, x.PictureMediaId });
                    table.ForeignKey(
                        name: "FK_PictureAuthor_Creators_AuthorId",
                        column: x => x.AuthorId,
                        principalTable: "Creators",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_PictureAuthor_Pictures_PictureMediaId",
                        column: x => x.PictureMediaId,
                        principalTable: "Pictures",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "PictureIllustrator",
                columns: table => new
                {
                    IllustratorId = table.Column<int>(type: "INTEGER", nullable: false),
                    PictureMediaId = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PictureIllustrator", x => new { x.IllustratorId, x.PictureMediaId });
                    table.ForeignKey(
                        name: "FK_PictureIllustrator_Creators_IllustratorId",
                        column: x => x.IllustratorId,
                        principalTable: "Creators",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_PictureIllustrator_Pictures_PictureMediaId",
                        column: x => x.PictureMediaId,
                        principalTable: "Pictures",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "TextIllustrators",
                columns: table => new
                {
                    IllustratorsId = table.Column<int>(type: "INTEGER", nullable: false),
                    TextMediaId = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TextIllustrators", x => new { x.IllustratorsId, x.TextMediaId });
                    table.ForeignKey(
                        name: "FK_TextIllustrators_Creators_IllustratorsId",
                        column: x => x.IllustratorsId,
                        principalTable: "Creators",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_TextIllustrators_Texts_TextMediaId",
                        column: x => x.TextMediaId,
                        principalTable: "Texts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "VideoActor",
                columns: table => new
                {
                    ActorId = table.Column<int>(type: "INTEGER", nullable: false),
                    VideoMediaId = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_VideoActor", x => new { x.ActorId, x.VideoMediaId });
                    table.ForeignKey(
                        name: "FK_VideoActor_Creators_ActorId",
                        column: x => x.ActorId,
                        principalTable: "Creators",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_VideoActor_Videos_VideoMediaId",
                        column: x => x.VideoMediaId,
                        principalTable: "Videos",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "VideoDirector",
                columns: table => new
                {
                    DirectorId = table.Column<int>(type: "INTEGER", nullable: false),
                    VideoMediaId = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_VideoDirector", x => new { x.DirectorId, x.VideoMediaId });
                    table.ForeignKey(
                        name: "FK_VideoDirector_Creators_DirectorId",
                        column: x => x.DirectorId,
                        principalTable: "Creators",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_VideoDirector_Videos_VideoMediaId",
                        column: x => x.VideoMediaId,
                        principalTable: "Videos",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "VideoIllustrator",
                columns: table => new
                {
                    IllustratorId = table.Column<int>(type: "INTEGER", nullable: false),
                    VideoMediaId = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_VideoIllustrator", x => new { x.IllustratorId, x.VideoMediaId });
                    table.ForeignKey(
                        name: "FK_VideoIllustrator_Creators_IllustratorId",
                        column: x => x.IllustratorId,
                        principalTable: "Creators",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_VideoIllustrator_Videos_VideoMediaId",
                        column: x => x.VideoMediaId,
                        principalTable: "Videos",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "VideoMaker",
                columns: table => new
                {
                    MakerId = table.Column<int>(type: "INTEGER", nullable: false),
                    VideoMediaId = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_VideoMaker", x => new { x.MakerId, x.VideoMediaId });
                    table.ForeignKey(
                        name: "FK_VideoMaker_Circles_MakerId",
                        column: x => x.MakerId,
                        principalTable: "Circles",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_VideoMaker_Videos_VideoMediaId",
                        column: x => x.VideoMediaId,
                        principalTable: "Videos",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "VideoMusician",
                columns: table => new
                {
                    MusicianId = table.Column<int>(type: "INTEGER", nullable: false),
                    VideoMediaId = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_VideoMusician", x => new { x.MusicianId, x.VideoMediaId });
                    table.ForeignKey(
                        name: "FK_VideoMusician_Creators_MusicianId",
                        column: x => x.MusicianId,
                        principalTable: "Creators",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_VideoMusician_Videos_VideoMediaId",
                        column: x => x.VideoMediaId,
                        principalTable: "Videos",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "VideoScreenWriter",
                columns: table => new
                {
                    ScreenWriterId = table.Column<int>(type: "INTEGER", nullable: false),
                    VideoMediaId = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_VideoScreenWriter", x => new { x.ScreenWriterId, x.VideoMediaId });
                    table.ForeignKey(
                        name: "FK_VideoScreenWriter_Creators_ScreenWriterId",
                        column: x => x.ScreenWriterId,
                        principalTable: "Creators",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_VideoScreenWriter_Videos_VideoMediaId",
                        column: x => x.VideoMediaId,
                        principalTable: "Videos",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AudioAuthor_AuthorId",
                table: "AudioAuthor",
                column: "AuthorId");

            migrationBuilder.CreateIndex(
                name: "IX_AudioIllustrator_IllustratorId",
                table: "AudioIllustrator",
                column: "IllustratorId");

            migrationBuilder.CreateIndex(
                name: "IX_AudioMusician_MusicianId",
                table: "AudioMusician",
                column: "MusicianId");

            migrationBuilder.CreateIndex(
                name: "IX_AudioScreenWriter_ScreenWriterId",
                table: "AudioScreenWriter",
                column: "ScreenWriterId");

            migrationBuilder.CreateIndex(
                name: "IX_AudioVoiceActor_VoiceActorId",
                table: "AudioVoiceActor",
                column: "VoiceActorId");

            migrationBuilder.CreateIndex(
                name: "IX_Circles_AvatarId",
                table: "Circles",
                column: "AvatarId");

            migrationBuilder.CreateIndex(
                name: "IX_Creators_AvatarId",
                table: "Creators",
                column: "AvatarId");

            migrationBuilder.CreateIndex(
                name: "IX_GameAuthor_GameMediaId",
                table: "GameAuthor",
                column: "GameMediaId");

            migrationBuilder.CreateIndex(
                name: "IX_GameIllustrator_IllustratorId",
                table: "GameIllustrator",
                column: "IllustratorId");

            migrationBuilder.CreateIndex(
                name: "IX_GameMusician_MusicianId",
                table: "GameMusician",
                column: "MusicianId");

            migrationBuilder.CreateIndex(
                name: "IX_GameScreenWriter_ScreenWriterId",
                table: "GameScreenWriter",
                column: "ScreenWriterId");

            migrationBuilder.CreateIndex(
                name: "IX_GameVoiceActor_VoiceActorId",
                table: "GameVoiceActor",
                column: "VoiceActorId");

            migrationBuilder.CreateIndex(
                name: "IX_Images_Hash",
                table: "Images",
                column: "Hash");

            migrationBuilder.CreateIndex(
                name: "IX_Images_MediaId",
                table: "Images",
                column: "MediaId");

            migrationBuilder.CreateIndex(
                name: "IX_Images_Name",
                table: "Images",
                column: "Name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_MediaCreator_CreatorId",
                table: "MediaCreator",
                column: "CreatorId");

            migrationBuilder.CreateIndex(
                name: "IX_MediaFavorite_FavoriteId",
                table: "MediaFavorite",
                column: "FavoriteId");

            migrationBuilder.CreateIndex(
                name: "IX_MediaRelationship_RelatedMediaId",
                table: "MediaRelationship",
                column: "RelatedMediaId");

            migrationBuilder.CreateIndex(
                name: "IX_Medias_CategoryId",
                table: "Medias",
                column: "CategoryId");

            migrationBuilder.CreateIndex(
                name: "IX_Medias_CircleId",
                table: "Medias",
                column: "CircleId");

            migrationBuilder.CreateIndex(
                name: "IX_Medias_PosterId",
                table: "Medias",
                column: "PosterId");

            migrationBuilder.CreateIndex(
                name: "IX_Medias_Title",
                table: "Medias",
                column: "Title",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_MediaSources_FullPath",
                table: "MediaSources",
                column: "FullPath",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_MediaSources_MediaBaseId",
                table: "MediaSources",
                column: "MediaBaseId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_MediaTag_TagId",
                table: "MediaTag",
                column: "TagId");

            migrationBuilder.CreateIndex(
                name: "IX_PendingIdentifications_IdentifiedAt",
                table: "PendingIdentifications",
                column: "IdentifiedAt");

            migrationBuilder.CreateIndex(
                name: "IX_PendingIdentifications_MediaSourceId",
                table: "PendingIdentifications",
                column: "MediaSourceId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PictureActor_PictureMediaId",
                table: "PictureActor",
                column: "PictureMediaId");

            migrationBuilder.CreateIndex(
                name: "IX_PictureAuthor_PictureMediaId",
                table: "PictureAuthor",
                column: "PictureMediaId");

            migrationBuilder.CreateIndex(
                name: "IX_PictureIllustrator_PictureMediaId",
                table: "PictureIllustrator",
                column: "PictureMediaId");

            migrationBuilder.CreateIndex(
                name: "IX_TagMappings_SourceName",
                table: "TagMappings",
                column: "SourceName",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_TagMappings_TargetTagId",
                table: "TagMappings",
                column: "TargetTagId");

            migrationBuilder.CreateIndex(
                name: "IX_Tags_TopTagId",
                table: "Tags",
                column: "TopTagId");

            migrationBuilder.CreateIndex(
                name: "IX_TextIllustrators_TextMediaId",
                table: "TextIllustrators",
                column: "TextMediaId");

            migrationBuilder.CreateIndex(
                name: "IX_Texts_AuthorId",
                table: "Texts",
                column: "AuthorId");

            migrationBuilder.CreateIndex(
                name: "IX_Users_Username",
                table: "Users",
                column: "Username",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_VideoActor_VideoMediaId",
                table: "VideoActor",
                column: "VideoMediaId");

            migrationBuilder.CreateIndex(
                name: "IX_VideoDirector_VideoMediaId",
                table: "VideoDirector",
                column: "VideoMediaId");

            migrationBuilder.CreateIndex(
                name: "IX_VideoIllustrator_VideoMediaId",
                table: "VideoIllustrator",
                column: "VideoMediaId");

            migrationBuilder.CreateIndex(
                name: "IX_VideoMaker_VideoMediaId",
                table: "VideoMaker",
                column: "VideoMediaId");

            migrationBuilder.CreateIndex(
                name: "IX_VideoMusician_VideoMediaId",
                table: "VideoMusician",
                column: "VideoMediaId");

            migrationBuilder.CreateIndex(
                name: "IX_VideoScreenWriter_VideoMediaId",
                table: "VideoScreenWriter",
                column: "VideoMediaId");

            migrationBuilder.AddForeignKey(
                name: "FK_AudioAuthor_Audios_AudioMediaId",
                table: "AudioAuthor",
                column: "AudioMediaId",
                principalTable: "Audios",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_AudioAuthor_Creators_AuthorId",
                table: "AudioAuthor",
                column: "AuthorId",
                principalTable: "Creators",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_AudioIllustrator_Audios_AudioMediaId",
                table: "AudioIllustrator",
                column: "AudioMediaId",
                principalTable: "Audios",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_AudioIllustrator_Creators_IllustratorId",
                table: "AudioIllustrator",
                column: "IllustratorId",
                principalTable: "Creators",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_AudioMusician_Audios_AudioMediaId",
                table: "AudioMusician",
                column: "AudioMediaId",
                principalTable: "Audios",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_AudioMusician_Creators_MusicianId",
                table: "AudioMusician",
                column: "MusicianId",
                principalTable: "Creators",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_Audios_Medias_Id",
                table: "Audios",
                column: "Id",
                principalTable: "Medias",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_AudioScreenWriter_Creators_ScreenWriterId",
                table: "AudioScreenWriter",
                column: "ScreenWriterId",
                principalTable: "Creators",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_AudioVoiceActor_Creators_VoiceActorId",
                table: "AudioVoiceActor",
                column: "VoiceActorId",
                principalTable: "Creators",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_Circles_Images_AvatarId",
                table: "Circles",
                column: "AvatarId",
                principalTable: "Images",
                principalColumn: "Id");

            migrationBuilder.AddForeignKey(
                name: "FK_Creators_Images_AvatarId",
                table: "Creators",
                column: "AvatarId",
                principalTable: "Images",
                principalColumn: "Id");

            migrationBuilder.AddForeignKey(
                name: "FK_GameAuthor_Games_GameMediaId",
                table: "GameAuthor",
                column: "GameMediaId",
                principalTable: "Games",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_GameIllustrator_Games_GameMediaId",
                table: "GameIllustrator",
                column: "GameMediaId",
                principalTable: "Games",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_GameMusician_Games_GameMediaId",
                table: "GameMusician",
                column: "GameMediaId",
                principalTable: "Games",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_Games_Medias_Id",
                table: "Games",
                column: "Id",
                principalTable: "Medias",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_Images_Medias_MediaId",
                table: "Images",
                column: "MediaId",
                principalTable: "Medias",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Images_Medias_MediaId",
                table: "Images");

            migrationBuilder.DropTable(
                name: "AudioAuthor");

            migrationBuilder.DropTable(
                name: "AudioIllustrator");

            migrationBuilder.DropTable(
                name: "AudioMusician");

            migrationBuilder.DropTable(
                name: "AudioScreenWriter");

            migrationBuilder.DropTable(
                name: "AudioVoiceActor");

            migrationBuilder.DropTable(
                name: "GameAuthor");

            migrationBuilder.DropTable(
                name: "GameIllustrator");

            migrationBuilder.DropTable(
                name: "GameMusician");

            migrationBuilder.DropTable(
                name: "GameScreenWriter");

            migrationBuilder.DropTable(
                name: "GameVoiceActor");

            migrationBuilder.DropTable(
                name: "MediaCreator");

            migrationBuilder.DropTable(
                name: "MediaFavorite");

            migrationBuilder.DropTable(
                name: "MediaRelationship");

            migrationBuilder.DropTable(
                name: "MediaTag");

            migrationBuilder.DropTable(
                name: "PendingIdentifications");

            migrationBuilder.DropTable(
                name: "PictureActor");

            migrationBuilder.DropTable(
                name: "PictureAuthor");

            migrationBuilder.DropTable(
                name: "PictureIllustrator");

            migrationBuilder.DropTable(
                name: "TagMappings");

            migrationBuilder.DropTable(
                name: "TextIllustrators");

            migrationBuilder.DropTable(
                name: "Users");

            migrationBuilder.DropTable(
                name: "VideoActor");

            migrationBuilder.DropTable(
                name: "VideoDirector");

            migrationBuilder.DropTable(
                name: "VideoIllustrator");

            migrationBuilder.DropTable(
                name: "VideoMaker");

            migrationBuilder.DropTable(
                name: "VideoMusician");

            migrationBuilder.DropTable(
                name: "VideoScreenWriter");

            migrationBuilder.DropTable(
                name: "Audios");

            migrationBuilder.DropTable(
                name: "Games");

            migrationBuilder.DropTable(
                name: "Favorites");

            migrationBuilder.DropTable(
                name: "MediaSources");

            migrationBuilder.DropTable(
                name: "Pictures");

            migrationBuilder.DropTable(
                name: "Tags");

            migrationBuilder.DropTable(
                name: "Texts");

            migrationBuilder.DropTable(
                name: "Videos");

            migrationBuilder.DropTable(
                name: "TopTags");

            migrationBuilder.DropTable(
                name: "Creators");

            migrationBuilder.DropTable(
                name: "Medias");

            migrationBuilder.DropTable(
                name: "Categories");

            migrationBuilder.DropTable(
                name: "Circles");

            migrationBuilder.DropTable(
                name: "Images");
        }
    }
}
