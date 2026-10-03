using System.Collections.Immutable;
using System.Numerics;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Engine;
using Beutl.Media;

namespace Beutl.Graphics3D.Models;

public sealed partial class Model3D
{
    /// <summary>
    /// Gets the indices of the file's animations that move a part of the model.
    /// </summary>
    internal IReadOnlyList<int> AnimatableAnimationIndices()
    {
        if (Source.Value is not { RootNode: { } root, AnimationNames: { } names } source)
            return [];

        ImmutableArray<ModelNodePlan> plans = CreateNodePlans(source, root);
        return [.. Enumerable.Range(0, names.Count).Where(index => plans.Any(plan => Moves(plan, index)))];

        static bool Moves(ModelNodePlan plan, int index)
            => (!plan.Node.Animations.IsEmpty && plan.Node.Animations[index] != null)
                || plan.Children.Any(child => Moves(child, index));
    }

    internal bool CanApplyAnimation() => FindAnimationTargets().Count > 0;

    internal void ApplyAnimation(int index)
    {
        foreach (var (node, target) in FindAnimationTargets())
        {
            Apply(target.Position, node.Animations, static animation => animation.Position);
            Apply(target.Rotation, node.Animations, static animation => animation.Rotation);
            Apply(target.Scale, node.Animations, static animation => animation.Scale);
        }

        void Apply(
            IExpressionProperty<Vector3> property,
            ImmutableArray<ModelNodeAnimation?> animations,
            Func<ModelNodeAnimation, ImmutableArray<ModelAnimationKey>> getKeys)
        {
