namespace Beutl;

public class ReferenceResolver(IHierarchical anchor, Guid id)
{
    public async Task<ICoreObject> Resolve()
    {
        var root = anchor.HierarchicalRoot;
        if (root == null)
        {
            var tcs = new TaskCompletionSource<IHierarchicalRoot>();
            void OnAttachedToHierarchy(object? sender, HierarchyAttachmentEventArgs e)
            {
                anchor.AttachedToHierarchy -= OnAttachedToHierarchy;
                tcs.SetResult(e.Root);
            }
