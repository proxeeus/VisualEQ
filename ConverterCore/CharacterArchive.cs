using System;
using System.Collections.Generic;
using System.Linq;
using VisualEQ.LegacyFileReader;

namespace VisualEQ.ConverterCore
{
    public enum AnimationFrames
    {
        All,
        First,
        Last
    }

    // Which of a model's animations to build. "" is the bind pose, which every model has.
    public class AnimationPlan
    {
        // P01 is what the client plays for a standing spawn (eqgame.exe 0x48ed8d, number 0x20).
        // The others are for the few models without it. They walk, turn or sit down, so only
        // their first frame is of use: someone standing.
        static readonly string[] Idle = { "P01", "P02", "P03", "L01", "L02", "L03", "O01", "STA", "POS" };

        public static readonly AnimationPlan Standing = new AnimationPlan(Idle, ChooseStanding);

        // To sit, the client plays P02 once, then P07 over and over (0x4b45cb, 0x48ed8d). Without
        // a P07 the spawn stays as P02 left it.
        static readonly AnimationPlan Seated = new AnimationPlan(
            Idle.Concat(new[] { "P07" }).ToArray(),
            available =>
                available.Contains("P07") ? new[] { ("P07", AnimationFrames.All) }
                : available.Contains("P02") ? new[] { ("P02", AnimationFrames.Last) }
                : ChooseStanding(available));

        // The skeleton's P02 is it getting up. The client plays that one backwards and never
        // follows it with a P07: a sitting skeleton is a heap of bones on the ground.
        static readonly AnimationPlan SeatedSkeleton = new AnimationPlan(
            Idle, available => available.Contains("P02") ? new[] { ("P02", AnimationFrames.First) } : ChooseStanding(available));

        public static AnimationPlan SeatedFor(string model) => model == "SKE" ? SeatedSkeleton : Seated;

        public static readonly AnimationPlan Everything = new AnimationPlan(
            Idle, available => new[] { "" }.Concat(available).Select(x => (x, AnimationFrames.All)).ToArray());

        public readonly IReadOnlyList<string> Candidates;
        public readonly Func<IReadOnlyCollection<string>, IReadOnlyList<(string Name, AnimationFrames Frames)>> Choose;

        AnimationPlan(
            IReadOnlyList<string> candidates,
            Func<IReadOnlyCollection<string>, IReadOnlyList<(string, AnimationFrames)>> choose)
        {
            Candidates = candidates;
            Choose = choose;
        }

        static IReadOnlyList<(string, AnimationFrames)> ChooseStanding(IReadOnlyCollection<string> available)
        {
            var name = Idle.FirstOrDefault(available.Contains) ?? "";
            return new[] { (name, name == "P01" ? AnimationFrames.All : AnimationFrames.First) };
        }
    }

    // The character files that go together: qeynos_chr.s3d, or global_chr.s3d and global_chr1.s3d.
    public class CharacterArchive
    {
        public readonly string Name;

        readonly Lazy<IReadOnlyList<Wld>> LazyWlds;
        readonly Lazy<IReadOnlyList<Wld>> LazyDonors;
        readonly Lazy<IReadOnlyList<Wld>> LazyArmor;

        // `donors` hold the animations that these files' models may lack. Looked up when first
        // needed, because donors have donors too: each other. `armor` holds more armor for the
        // player races, see Converter.ArmorNames.
        public CharacterArchive(
            string name, IEnumerable<string> paths,
            Func<IEnumerable<CharacterArchive>> donors, Func<IEnumerable<CharacterArchive>> armor)
        {
            Name = name;
            LazyDonors = new Lazy<IReadOnlyList<Wld>>(() => donors().SelectMany(x => x.Wlds).ToList());
            LazyArmor = new Lazy<IReadOnlyList<Wld>>(() => armor().SelectMany(x => x.Wlds).ToList());
            var files = paths.ToList();
            LazyWlds = new Lazy<IReadOnlyList<Wld>>(() => files
                .Select(path => new S3D(path))
                .SelectMany(s3d => s3d.Where(fn => fn.EndsWith(".wld")).Select(fn => new Wld(s3d, fn)))
                .ToList());
        }

        public IReadOnlyList<Wld> Wlds => LazyWlds.Value;
        public IReadOnlyList<Wld> Donors => LazyDonors.Value;
        public IReadOnlyList<Wld> Armor => LazyArmor.Value;

        public IEnumerable<(Wld Wld, string Name, Fragment14 Actor)> Actors() =>
            Wlds.SelectMany(wld => wld.GetFragments<Fragment14>().Select(x => (wld, x.Name, x.Fragment)));
    }
}
