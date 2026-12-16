namespace NineKgTools.Core.Models.Favorites;

public static class StaticFavorites
{
    public const int DefaultFavoriteId = 1;
    public static Favorite DefaultFavorite => new() { Id = DefaultFavoriteId, Name = "默认收藏夹" };

    public static List<Favorite> Copy(this List<Favorite> favorites)
    {
        return favorites.Select(favorite => favorite.Copy()).ToList();
    }
    
}