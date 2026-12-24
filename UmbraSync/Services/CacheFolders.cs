namespace UmbraSync.Services;

public sealed class CacheFolders(string configDirectory)
{
    public string Root { get; } = Path.Combine(configDirectory, "cache");
    public string Profiles => Path.Combine(Root, "profiles");
    public string Syncshells => Path.Combine(Root, "syncshells");
    public string Previews => Path.Combine(Root, "previews");
    public string Housing => Path.Combine(Root, "housing");

    public string ProfilesOf(string uid) => Path.Combine(Profiles, uid);
    public string ProfileIndexOf(string uid) => Path.Combine(ProfilesOf(uid), "profiles.json");
    public string LastSeenIndexOf(string uid) => Path.Combine(ProfilesOf(uid), "last-seen.json");
    public string ProfileImagesOf(string uid) => Path.Combine(ProfilesOf(uid), "images");
}
