// Column layout for the group boxes of a settings tab, the Photino twin of the Avalonia
// ColumnFlowPanel (CryptoScanner.Config/Controls/ColumnFlowPanel.cs) - keep the rules the same.
//
// A flex-wrap row is as high as its highest box, which leaves an empty area under the small boxes
// next to a tall one. Here every block goes, in document order, under the shortest column it fits
// in, and every number of columns the width allows is tried; the lowest layout wins. A column is as
// wide as its widest block, blocks keep their own width and sit on the left. At most MAX_COLUMNS
// columns are used: more columns on a wide screen scatter the boxes of one tab over the whole width.
//
// Consecutive children with the same data-flow-group form one block: they stay together, in their
// order, in one column (the group boxes of one strategy).
//
// Usage: window.columnFlow.attach(element) - idempotent, call it after every render.
(function () {
    const COLUMN_SPACING = 10;
    const ROW_SPACING = 14;
    const MAX_COLUMNS = 2;

    function blocksOf(container) {
        const blocks = [];
        let previousKey = null;
        for (const el of container.children) {
            if (getComputedStyle(el).display === 'none')
                continue;
            const key = el.dataset.flowGroup || null;
            if (key !== null && key === previousKey)
                blocks[blocks.length - 1].elements.push(el);
            else
                blocks.push({ elements: [el] });
            previousKey = key;
        }
        return blocks;
    }

    // The outer size of an element, margins included (a group box has a top margin for its caption).
    function outerSize(el) {
        const style = getComputedStyle(el);
        const rect = el.getBoundingClientRect();
        return {
            width: rect.width + parseFloat(style.marginLeft) + parseFloat(style.marginRight),
            height: rect.height + parseFloat(style.marginTop) + parseFloat(style.marginBottom)
        };
    }

    function totalWidth(widths, filled, column, childWidth) {
        let total = 0, used = 0;
        for (let c = 0; c < widths.length; c++) {
            if (filled[c] === 0 && c !== column)
                continue;
            total += c === column ? Math.max(widths[c], childWidth) : widths[c];
            used++;
        }
        return total + Math.max(0, used - 1) * COLUMN_SPACING;
    }

    // Shortest column first (leftmost of equally short ones); null when a block fits nowhere or a
    // column stays empty (then a lower column count does the same job).
    function assign(sizes, columnCount, availableWidth) {
        const widths = new Array(columnCount).fill(0);
        const heights = new Array(columnCount).fill(0);
        const filled = new Array(columnCount).fill(0);
        const columnOf = [];
        for (const size of sizes) {
            const order = [...Array(columnCount).keys()].sort((a, b) => heights[a] - heights[b] || a - b);
            const chosen = order.find(c => totalWidth(widths, filled, c, size.width) <= availableWidth + 0.5);
            if (chosen === undefined)
                return null;
            columnOf.push(chosen);
            widths[chosen] = Math.max(widths[chosen], size.width);
            heights[chosen] += (filled[chosen] > 0 ? ROW_SPACING : 0) + size.height;
            filled[chosen]++;
        }
        if (filled.some(f => f === 0))
            return null;
        return { columnOf, height: Math.max(...heights), columnCount };
    }

    function layout(container) {
        const blocks = blocksOf(container);

        // Measure every element on its own, at the left edge, so its natural width counts.
        for (const block of blocks)
            for (const el of block.elements) {
                el.style.position = 'absolute';
                el.style.left = '0px';
                el.style.top = '0px';
            }

        const availableWidth = container.clientWidth;
        const sizes = blocks.map(block => {
            let width = 0, height = 0;
            block.elements.forEach((el, i) => {
                const size = outerSize(el);
                width = Math.max(width, size.width);
                height += size.height + (i > 0 ? ROW_SPACING : 0);
                el._flowSize = size;
            });
            return { width, height };
        });

        if (sizes.length === 0) {
            container.style.height = '0px';
            return;
        }

        // One column always works, even when a block is wider than the dialog.
        let best = assign(sizes, 1, Infinity);
        for (let columnCount = 2; columnCount <= Math.min(sizes.length, MAX_COLUMNS); columnCount++) {
            const candidate = assign(sizes, columnCount, availableWidth);
            // Only a strictly lower layout wins: with equal heights the narrower one is kept.
            if (candidate && candidate.height < best.height - 0.5)
                best = candidate;
        }

        const widths = new Array(best.columnCount).fill(0);
        sizes.forEach((size, i) => widths[best.columnOf[i]] = Math.max(widths[best.columnOf[i]], size.width));
        const lefts = [0];
        for (let c = 1; c < best.columnCount; c++)
            lefts.push(lefts[c - 1] + widths[c - 1] + COLUMN_SPACING);

        const tops = new Array(best.columnCount).fill(0);
        blocks.forEach((block, i) => {
            const column = best.columnOf[i];
            for (const el of block.elements) {
                // left/top place the margin box; the margin itself is added by the browser.
                el.style.left = lefts[column] + 'px';
                el.style.top = tops[column] + 'px';
                tops[column] += el._flowSize.height + ROW_SPACING;
            }
        });

        container.style.height = Math.max(0, Math.max(...tops) - ROW_SPACING) + 'px';
    }

    function schedule(container) {
        if (container._flowPending)
            return;
        container._flowPending = true;
        requestAnimationFrame(() => {
            container._flowPending = false;
            if (container.isConnected)
                layout(container);
        });
    }

    function observeChildren(container) {
        container._flowResize.disconnect();
        container._flowResize.observe(container);
        for (const el of container.children)
            container._flowResize.observe(el);
    }

    function attach(container) {
        if (!container)
            return;
        if (!container._flowResize) {
            container.style.position = 'relative';
            // Width of the container (dialog resized) or of a box (a field shown or hidden).
            container._flowResize = new ResizeObserver(() => schedule(container));
            // Boxes added or removed (another strategy tab chosen).
            container._flowMutation = new MutationObserver(() => {
                observeChildren(container);
                schedule(container);
            });
            container._flowMutation.observe(container, { childList: true });
        }
        observeChildren(container);
        schedule(container);
    }

    window.columnFlow = { attach };
})();
