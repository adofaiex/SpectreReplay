using System;
using System.Collections.Generic;

namespace SpectreReplay.Ui
{
    // 叶子按菜单顺序对应现有页面分组。插入中间层级不会改变叶子的分组索引。
    internal sealed class SettingsMenuNode
    {
        internal readonly string Key;
        internal readonly SettingsMenuNode[] Children;
        internal readonly int LeafCount;
        internal bool IsLeaf => Children.Length == 0;

        internal SettingsMenuNode(string key, params SettingsMenuNode[] children)
        {
            Key = key;
            Children = children;
            LeafCount = IsLeaf ? 1 : 0;
            foreach (var child in children) LeafCount += child.LeafCount;
        }

        public static implicit operator SettingsMenuNode(string key) => new SettingsMenuNode(key);

        internal IEnumerable<string> LeafKeys()
        {
            if (IsLeaf) yield return Key;
            foreach (var child in Children)
                foreach (var key in child.LeafKeys()) yield return key;
        }

        internal void ExpandPath(int leaf, HashSet<SettingsMenuNode> expanded)
        {
            if (IsLeaf) return;
            expanded.Add(this);
            foreach (var child in Children)
            {
                if (leaf < child.LeafCount) { child.ExpandPath(leaf, expanded); return; }
                leaf -= child.LeafCount;
            }
        }

        internal readonly struct Row
        {
            internal readonly SettingsMenuNode Node;
            internal readonly int Page, FirstLeaf, Depth;
            internal readonly float Reveal;
            internal Row(SettingsMenuNode node, int page, int firstLeaf, int depth, float reveal = 1f)
            { Node = node; Page = page; FirstLeaf = firstLeaf; Depth = depth; Reveal = reveal; }

            internal bool Contains(int page, int leaf) => page == Page && leaf >= FirstLeaf && leaf < FirstLeaf + Node.LeafCount;
        }

        internal void CollectAnimated(List<Row> rows, Func<SettingsMenuNode, float> progress,
            int page, int firstLeaf = 0, int depth = 0, float reveal = 1f)
        {
            rows.Add(new Row(this, page, firstLeaf, depth, reveal));
            if (IsLeaf) return;
            float expanded = progress(this);
            if (expanded <= 0f) return;
            // 每项用相同的时长。长分组缩短相邻项的间隔，末尾几项也能依次进出。
            int gaps = Children.Length - 1;
            float delayStep = Math.Min(0.075f, 0.36f / Math.Max(1, gaps));
            float duration = 1f - gaps * delayStep;
            for (int i = 0; i < Children.Length; i++)
            {
                var child = Children[i];
                float local = (expanded - i * delayStep) / duration;
                if (local > 0f)
                    child.CollectAnimated(rows, progress, page, firstLeaf, depth + 1, reveal * Ease(Math.Min(local, 1f)));
                firstLeaf += child.LeafCount;
            }
        }

        private static float Ease(float value) => value * value * (3f - 2f * value);
    }
}
