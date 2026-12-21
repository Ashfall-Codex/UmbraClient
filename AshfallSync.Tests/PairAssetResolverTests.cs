using Microsoft.Extensions.Logging.Abstractions;
using UmbraSync.API.Data;
using UmbraSync.FileCache;
using UmbraSync.MareConfiguration.Models;
using UmbraSync.PlayerData.Handlers;
using Xunit;

namespace AshfallSync.Tests;

public class PairAssetResolverTests
{
    private static PairAssetResolver Create(FakeFileCache cache,
        FakeForbiddenTransfers? forbidden = null,
        FakeCompressionSettings? compression = null,
        string uid = "UID1", string alias = "", CompressedAlternateManager? alternates = null)
        => new(NullLogger.Instance,
            new UserData(uid, string.IsNullOrEmpty(alias) ? null : alias),
            cache,
            alternates ?? new CompressedAlternateManager(),
            forbidden ?? new FakeForbiddenTransfers(),
            compression ?? new FakeCompressionSettings());

    private static PairAssetResolver.Resolution Resolve(PairAssetResolver resolver, CharacterData data,
        TextureCompressionMode mode = TextureCompressionMode.AlwaysSourceQuality)
        => resolver.Resolve(Guid.NewGuid(), data, mode, CancellationToken.None);

    [Fact]
    public void Fichier_present_produit_une_redirection()
    {
        var cache = new FakeFileCache().With("HASH1", "/cache/hash1.mdl");
        var data = Build.Data(Build.Replacement("HASH1", "chara/human/c0101/hair.mdl"));

        var result = Resolve(Create(cache), data);

        Assert.Empty(result.MissingFiles);
        Assert.Equal("/cache/hash1.mdl", result.ModdedPaths[("chara/human/c0101/hair.mdl", "HASH1")]);
    }
    
    [Fact]
    public void Fichier_absent_ne_produit_aucune_redirection()
    {
        var cache = new FakeFileCache().With("PRESENT", "/cache/present.mdl");
        var data = Build.Data(
            Build.Replacement("PRESENT", "chara/present.mdl"),
            Build.Replacement("ABSENT", "chara/absent.mdl"));

        var result = Resolve(Create(cache), data);

        Assert.Single(result.MissingFiles);
        Assert.Equal("ABSENT", result.MissingFiles[0].Hash);
        Assert.True(result.ModdedPaths.ContainsKey(("chara/present.mdl", "PRESENT")));
        Assert.DoesNotContain(result.ModdedPaths.Keys, k => k.GamePath == "chara/absent.mdl");
    }
    
    [Fact]
    public void Un_remplacement_sans_hash_ni_swap_est_ignore()
    {
        var cache = new FakeFileCache().With("PRESENT", "/cache/present.mdl");
        var data = Build.Data(
            Build.Replacement("PRESENT", "chara/present.mdl"),
            Build.Replacement(string.Empty, "chara/vide.mdl"));

        var result = Resolve(Create(cache), data);

        Assert.Empty(result.MissingFiles);
        Assert.Single(result.ModdedPaths);
    }

    [Fact]
    public void HasMissingFiles_ignore_aussi_les_remplacements_sans_hash()
    {
        var data = Build.Data(Build.Replacement("   ", "chara/vide.mdl"));

        Assert.False(Create(new FakeFileCache()).HasMissingFiles(data));
    }

    [Fact]
    public void Un_hash_couvre_tous_ses_game_paths()
    {
        var cache = new FakeFileCache().With("SHARED", "/cache/shared.tex");
        var data = Build.Data(Build.Replacement("SHARED", "chara/a.tex", "chara/b.tex", "chara/c.tex"));

        var result = Resolve(Create(cache), data);

        Assert.Equal(3, result.ModdedPaths.Count);
        Assert.All(result.ModdedPaths.Values, v => Assert.Equal("/cache/shared.tex", v));
    }

    [Fact]
    public void Les_file_swaps_passent_sans_toucher_au_cache()
    {
        var data = Build.Data(Build.Swap("chara/vanilla/target.mdl", "chara/source.mdl"));

        var result = Resolve(Create(new FakeFileCache()), data);

        Assert.Empty(result.MissingFiles);
        Assert.Equal("chara/vanilla/target.mdl", result.ModdedPaths[("chara/source.mdl", null)]);
    }

    [Fact]
    public void Toujours_compresse_statut_inconnu_source_absente_reste_a_telecharger()
    {
        var data = Build.Data(Build.Replacement("SRC", "chara/body.tex"));

        var result = Resolve(Create(new FakeFileCache()), data, TextureCompressionMode.AlwaysCompressed);

        Assert.Single(result.MissingFiles);
        Assert.Equal("SRC", result.MissingFiles[0].Hash);
        Assert.DoesNotContain("SRC", result.LocallyPresentFiles);
    }

    [Fact]
    public void Toujours_compresse_statut_inconnu_source_presente_part_seulement_en_decouverte()
    {
        var cache = new FakeFileCache().With("SRC", "/cache/src.tex");
        var data = Build.Data(Build.Replacement("SRC", "chara/body.tex"));

        var result = Resolve(Create(cache), data, TextureCompressionMode.AlwaysCompressed);

        Assert.Single(result.MissingFiles);
        Assert.Contains("SRC", result.LocallyPresentFiles);
        Assert.Empty(result.ModdedPaths);
    }

    [Fact]
    public void Toujours_compresse_un_fichier_qui_n_est_pas_une_texture_ne_part_pas_en_decouverte()
    {
        var cache = new FakeFileCache().With("MODEL", "/cache/model.mdl");
        var data = Build.Data(Build.Replacement("MODEL", "chara/body.mdl"));

        var result = Resolve(Create(cache), data, TextureCompressionMode.AlwaysCompressed);

        Assert.Empty(result.MissingFiles);
        Assert.Empty(result.LocallyPresentFiles);
        Assert.Equal("/cache/model.mdl", result.ModdedPaths[("chara/body.mdl", "MODEL")]);
    }

    [Fact]
    public void Toujours_compresse_une_texture_atex_part_en_decouverte()
    {
        var cache = new FakeFileCache().With("VFX", "/cache/vfx.atex");
        var data = Build.Data(Build.Replacement("VFX", "vfx/common/texture/fire.atex"));

        var result = Resolve(Create(cache), data, TextureCompressionMode.AlwaysCompressed);

        Assert.Single(result.MissingFiles);
        Assert.Contains("VFX", result.LocallyPresentFiles);
    }

    [Fact]
    public void Extension_manquante_declenche_une_migration_et_un_flush()
    {
        var cache = new FakeFileCache().With("NOEXT", "/cache/noext");
        var data = Build.Data(Build.Replacement("NOEXT", "chara/thing.mdl"));

        var result = Resolve(Create(cache), data);

        Assert.Equal(1, cache.FlushCount);
        Assert.Equal("/cache/noext.mdl", result.ModdedPaths[("chara/thing.mdl", "NOEXT")]);
    }

    [Fact]
    public void HasMissingFiles_ignore_les_transferts_interdits()
    {
        var data = Build.Data(Build.Replacement("FORBIDDEN", "chara/x.mdl"));
        var resolver = Create(new FakeFileCache(), new FakeForbiddenTransfers("FORBIDDEN"));

        Assert.False(resolver.HasMissingFiles(data));
    }

    [Fact]
    public void HasMissingFiles_signale_un_fichier_telechargeable()
    {
        var data = Build.Data(Build.Replacement("RETRIABLE", "chara/x.mdl"));

        Assert.True(Create(new FakeFileCache()).HasMissingFiles(data));
    }

    [Fact]
    public void HasMissingFiles_purge_les_entrees_fantomes()
    {
        var cache = new FakeFileCache().With("GHOST", "/cache/ghost.mdl", existsOnDisk: false);
        var data = Build.Data(Build.Replacement("GHOST", "chara/x.mdl"));

        Assert.True(Create(cache).HasMissingFiles(data));
        Assert.Equal(["GHOST"], cache.Removed);
    }

    [Fact]
    public void Une_exception_transitoire_relance_la_resolution_complete()
    {
        var cache = new FakeFileCache().With("HASH1", "/cache/hash1.mdl").With("HASH2", "/cache/hash2.mdl");
        cache.FailingLookups = 1;
        var data = Build.Data(
            Build.Replacement("HASH1", "chara/one.mdl"),
            Build.Replacement("HASH2", "chara/two.mdl"));

        var result = Resolve(Create(cache), data);

        Assert.Empty(result.MissingFiles);
        Assert.Equal(2, result.ModdedPaths.Count);
    }

    [Fact]
    public void Une_exception_persistante_remonte_au_lieu_d_une_resolution_partielle()
    {
        var cache = new FakeFileCache().With("HASH1", "/cache/hash1.mdl");
        cache.FailingLookups = int.MaxValue;
        var data = Build.Data(Build.Replacement("HASH1", "chara/one.mdl"));

        Assert.Throws<InvalidOperationException>(() => Resolve(Create(cache), data));
    }

    [Fact]
    public void HasMissingFiles_accepte_la_texture_reduite_quand_l_original_a_ete_supprime()
    {
        var cache = new FakeFileCache().WithSubst("SHRUNK", "/cache/subst/shrunk.tex");
        var data = Build.Data(Build.Replacement("SHRUNK", "chara/body.tex"));

        Assert.False(Create(cache).HasMissingFiles(data));
    }

    [Fact]
    public void Un_uid_surcharge_force_la_qualite_source()
    {
        var compression = new FakeCompressionSettings
        {
            Mode = TextureCompressionMode.AlwaysCompressed,
            UidsToOverride = ["UID1"],
        };

        var resolver = Create(new FakeFileCache(), compression: compression);

        Assert.Equal(TextureCompressionMode.AlwaysSourceQuality, resolver.ComputeCompressedAlternateUsage());
    }

    [Fact]
    public void L_alias_est_reconnu_par_la_surcharge_au_meme_titre_que_l_uid()
    {
        var compression = new FakeCompressionSettings
        {
            Mode = TextureCompressionMode.AlwaysCompressed,
            UidsToOverride = ["MonAlias"],
        };

        var resolver = Create(new FakeFileCache(), compression: compression, uid: "UID1", alias: "MonAlias");

        Assert.Equal(TextureCompressionMode.AlwaysSourceQuality, resolver.ComputeCompressedAlternateUsage());
    }

    [Fact]
    public void Sans_surcharge_le_mode_global_s_applique()
    {
        var compression = new FakeCompressionSettings { Mode = TextureCompressionMode.AlwaysCompressed };

        var resolver = Create(new FakeFileCache(), compression: compression);

        Assert.Equal(TextureCompressionMode.AlwaysCompressed, resolver.ComputeCompressedAlternateUsage());
    }

    [Fact]
    public void HasMissingFiles_accepte_la_version_BC7_quand_la_source_n_est_pas_en_cache()
    {
        var alternates = new CompressedAlternateManager();
        alternates.SetCompressedAlternate("SRC", "BC7", neverWillHaveAlternate: false);
        var cache = new FakeFileCache().With("BC7", "/cache/bc7.tex");
        var data = Build.Data(Build.Replacement("SRC", "chara/skin.tex"));
        var compression = new FakeCompressionSettings { Mode = TextureCompressionMode.AlwaysCompressed };

        Assert.False(Create(cache, compression: compression, alternates: alternates).HasMissingFiles(data));
    }

    [Fact]
    public void HasMissingFiles_signale_la_version_BC7_absente_du_disque()
    {
        var alternates = new CompressedAlternateManager();
        alternates.SetCompressedAlternate("SRC", "BC7", neverWillHaveAlternate: false);
        var cache = new FakeFileCache().With("BC7", "/cache/bc7.tex", existsOnDisk: false);
        var data = Build.Data(Build.Replacement("SRC", "chara/skin.tex"));
        var compression = new FakeCompressionSettings { Mode = TextureCompressionMode.AlwaysCompressed };

        Assert.True(Create(cache, compression: compression, alternates: alternates).HasMissingFiles(data));
        Assert.Equal(["BC7"], cache.Removed);
    }

    [Fact]
    public void HasMissingFiles_ignore_la_version_BC7_en_qualite_source()
    {
        var alternates = new CompressedAlternateManager();
        alternates.SetCompressedAlternate("SRC", "BC7", neverWillHaveAlternate: false);
        var cache = new FakeFileCache().With("BC7", "/cache/bc7.tex");
        var data = Build.Data(Build.Replacement("SRC", "chara/skin.tex"));
        var compression = new FakeCompressionSettings { Mode = TextureCompressionMode.AlwaysSourceQuality };

        Assert.True(Create(cache, compression: compression, alternates: alternates).HasMissingFiles(data));
    }
}
