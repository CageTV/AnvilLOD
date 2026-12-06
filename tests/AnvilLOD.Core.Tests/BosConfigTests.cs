using AnvilLOD.Core.Lod;
using Xunit;

namespace AnvilLOD.Core.Tests;

/// <summary>Base Object Swapper configs: the grammar, the transform maths, and the cases the game treats differently.</summary>
public class BosConfigTests
{
    [Fact]
    public void A_global_form_swap_reads_both_editor_ids()
    {
        var file = BosFile.Parse("WSU_SWAP.ini", """
            ; Farmhouses
            [Forms]
            FarmInt2End01|ws_FarmInt2End01
            FarmIntEnd02|ws_FarmIntEnd02
            """);

        Assert.Equal(2, file.BaseSwaps.Count);
        Assert.Equal("FarmInt2End01", file.BaseSwaps[0].Source.Token);
        Assert.Equal("ws_FarmInt2End01", file.BaseSwaps[0].Targets[0].Token);
        Assert.Empty(file.BaseSwaps[0].Scope);
        Assert.Equal(BosChance.None, file.BaseSwaps[0].Chance);
    }

    [Fact]
    public void A_scoped_form_swap_keeps_every_named_location()
    {
        var file = BosFile.Parse("NVFH_SWAP.ini", """
            [Forms|RoriksteadLocation]
            Farmhouse01|NSWRMFarmhouse01

            [Forms|Brie2npassTundra08,Brie2npassTundra07]
            Farmhouse03|NSWRMFarmhouse03
            """);

        Assert.Equal(["RoriksteadLocation"], file.BaseSwaps[0].Scope.Select(s => s.Token));
        Assert.Equal(["Brie2npassTundra08", "Brie2npassTundra07"], file.BaseSwaps[1].Scope.Select(s => s.Token));
    }

    [Fact]
    public void Chance_swaps_are_told_apart_because_only_some_have_a_fixed_answer()
    {
        var file = BosFile.Parse("Windmills_SWAP.ini", """
            [Forms|ChillfurrowFarmLocation]
            FarmhouseWindmillFan|FarmhouseWindmillFan_I|NONE|chanceR(99)
            """);
        var rule = file.BaseSwaps[0];
        Assert.Equal(BosChance.Random, rule.Chance);
        Assert.Single(rule.Targets);

        var fixedChance = BosFile.Parse("Pelts_SWAP.ini", """
            [Forms]
            PeltHanging01|GMPeltHanging01A,GMPeltHanging01B|NONE|chanceS(85.8)
            """);
        Assert.Equal(BosChance.FixedReference, fixedChance.BaseSwaps[0].Chance);
        Assert.Equal(2, fixedChance.BaseSwaps[0].Targets.Count);
    }

    [Fact]
    public void A_form_token_needs_no_0x_and_keeps_only_the_plugins_own_bits()
    {
        var file = BosFile.Parse("DL Iceberg Size Variation_SWAP.ini", """
            [References]
            0007700C~Skyrim.esm|Icebergsmall02|scale(1.1)
            02005567~Skyrim.esm|Icebergsmall01|scale(1.0)
            0x9C36E~Skyrim.esm|IcebergLarge|scale(1.1)
            FE001804~ROPE.esp|0x804~ROPE.esp|scaleA(100)
            """);

        Assert.All(file.References, r => Assert.True(r.Reference.IsForm));
        Assert.Equal(0x7700Cu, file.References[0].Reference.LocalFormId);
        Assert.Equal(0x5567u, file.References[1].Reference.LocalFormId);
        Assert.Equal(0x9C36Eu, file.References[2].Reference.LocalFormId);
        Assert.Equal(0x804u, file.References[3].Reference.LocalFormId);
        Assert.Equal("Skyrim.esm", file.References[0].Reference.FormPlugin);
        Assert.False(file.References[0].Target.IsForm);
        Assert.False(BosTarget.Parse("Icebergsmall02").IsForm);
        Assert.False(BosTarget.Parse("NotHex~Skyrim.esm").IsForm);
    }

    [Fact]
    public void A_reference_line_carries_its_new_base_and_its_ops()
    {
        var file = BosFile.Parse("ROPE_SWAP.ini", """
            [References]
            0x35388~Dragonborn.esm|0x804~ROPE.esp|scaleA(100)
            0x64C19~Skyrim.esm|0x807~ROPE.esp|scaleA(100),rot(0,0,35.44)
            """);

        var first = file.References[0];
        Assert.True(first.Reference.IsForm);
        Assert.Equal("0x35388~Dragonborn.esm", first.Reference.Token);
        Assert.Equal("0x804~ROPE.esp", first.Target.Token);
        Assert.Equal(1f, first.Transform.Scale);
        Assert.True(first.Transform.ScaleAbsolute);

        // Two ops in one field, separated by a comma outside the parentheses.
        var second = file.References[1].Transform;
        Assert.Equal(1f, second.Scale);
        Assert.Equal(35.44f, second.Rotation!.Value.Z, 4);
        Assert.False(second.RotationAbsolute);
    }

    [Fact]
    public void A_transform_line_moves_the_reference_absolutely()
    {
        var file = BosFile.Parse("NOTWL_SWAP.ini", """
            [Transforms]
            0x2A092B~Nature of the Wild Lands.esp|posA(-48915.312500,-75292.757812,-2488.099365),rotA(0,0,-16.437983)
            """);

        var transform = file.References[0].Transform;
        Assert.True(transform.PositionAbsolute);
        Assert.True(transform.RotationAbsolute);
        Assert.Equal(-2488.099f, transform.Position!.Value.Z, 3);
        Assert.Equal(-16.437983f * MathF.PI / 180f, transform.ApplyRotation(System.Numerics.Vector3.Zero).Z, 5);
        Assert.True(file.References[0].Target.IsEmpty);
    }

    [Fact]
    public void Flags_of_0x800_hide_the_reference()
    {
        var file = BosFile.Parse("Remove_SWAP.ini", """
            [Transforms]
            0xBFB91~Skyrim.esm|posR(0,0,-10),flags(0x00000800)
            """);
        var transform = file.References[0].Transform;
        Assert.True(transform.Hides);
        Assert.False(transform.PositionAbsolute);
        Assert.Equal(new System.Numerics.Vector3(0, 0, -10), transform.ApplyPosition(System.Numerics.Vector3.Zero));
    }

    [Fact]
    public void Relative_scale_multiplies_and_absolute_scale_replaces()
    {
        var relative = BosTransform.Parse(["scale(0.94)"]);
        Assert.Equal(1.88f, relative.ApplyScale(2f), 4);

        var absolute = BosTransform.Parse(["scaleA(100)"]);
        Assert.Equal(1f, absolute.ApplyScale(0.25f), 4);

        var none = BosTransform.None;
        Assert.Equal(2f, none.ApplyScale(2f));
        Assert.Equal(new System.Numerics.Vector3(1, 2, 3), none.ApplyPosition(new System.Numerics.Vector3(1, 2, 3)));
    }

    [Fact]
    public void A_random_range_marks_the_reference_as_having_no_single_answer()
    {
        var file = BosFile.Parse("Random_SWAP.ini", """
            [Transforms]
            0x1234~Skyrim.esm|posA(0,0,1),rotA(0,0,2,0,0,90)
            """);
        Assert.True(file.References[0].Transform.IgnoresLod);
    }

    [Fact]
    public void AlphaTest_and_properties_are_read_without_inventing_a_base()
    {
        var file = BosFile.Parse("Misc_SWAP.ini", """
            [References]
            0x1234~Skyrim.esm|AlphaTest

            [Properties]
            SkyrimCloudDistant01|flags(0x00000800)
            """);

        Assert.True(file.References[0].Target.IsEmpty);
        Assert.True(file.References[0].Transform.IsEmpty);
    }

    [Fact]
    public void A_trailing_comment_is_not_stripped_which_is_why_the_parser_only_reads_whole_line_comments()
    {
        var file = BosFile.Parse("Comments_SWAP.ini", """
            ; a comment
            [Forms]
            A|B ; not a comment
            """);
        // BOS does not strip a trailing ";": the whole tail is part of the target name, which is why it must not be written.
        Assert.Single(file.BaseSwaps[0].Targets);
        Assert.Equal("B ; not a comment", file.BaseSwaps[0].Targets[0].Token);
    }

    [Fact]
    public void A_file_with_no_section_yields_nothing()
    {
        var file = BosFile.Parse("Empty_SWAP.ini", "0x1~a.esp|0x2~a.esp\n\n");
        Assert.Empty(file.BaseSwaps);
        Assert.Empty(file.References);
    }
}
