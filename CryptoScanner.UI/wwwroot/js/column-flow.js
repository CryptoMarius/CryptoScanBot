// Column layout for the group boxes of a settings tab, the Photino twin of the Avalonia
// ColumnFlowPanel (CryptoScanner.Config/Controls/ColumnFlowPanel.cs) - keep the rules the same.
//
// The blocks are filled in columns like a newspaper page: down the first column, then on to the
// next one. The reading order never changes; the width only decides how many columns there are and
// where a column breaks. A flex-wrap row moves the last box of a row to the start of the next row
// when the width shrinks, which made the boxes land in illogical places.
// The highest number of columns that fits in the width is used, and of that number the places to
// break that give the lowest height. A column is as wide as its widest block,
// blocks keep their own width and sit on the left. At most data-max-columns columns are used
// (2 when the container does not say). Inside a column, consecutive blocks that fit next to each
// other within the width of the column (the width of its widest block) share a row, left to right:
// two small boxes above a wide one sit side by side instead of under each other.
//
// Consecutive children with the same data-flow-group form one block: they stay together, in their
// order, in one column (the group boxes of one strategy).
//
// Usage: give the container the class column-flow (and data-max-columns when it may use more than
// 2 columns). Every such element on the page is attached automatically, also when Blazor renders it
// later; a screen only puts its group boxes in their logical order. window.columnFlow.attach(element)
// still works and is idempotent.
(function () {
    const COLUMN_SPACING = 10;
    const ROW_SPACING = 14;
    const DEFAULT_MAX_COLUMNS = 2;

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

    // Stacks the blocks from start up to (not including) end in one column as wide as the widest of
    // them: a block that still fits next to the previous one on its row goes there, otherwise it
    // starts a new row. Returns the height; fills offsets ({x, y} per block) when given.
    function columnHeight(sizes, start, end, offsets) {
        let columnWidth = 0;
        for (let i = start; i < end; i++)
            columnWidth = Math.max(columnWidth, sizes[i].width);

        let rowTop = 0, rowHeight = 0, rowRight = 0;
        for (let i = start; i < end; i++) {
            const size = sizes[i];
            let x;
            if (i > start && rowRight + COLUMN_SPACING + size.width <= columnWidth + 0.5) {
                x = rowRight + COLUMN_SPACING;
                rowHeight = Math.max(rowHeight, size.height);
            }
            else {
                if (i > start)
                    rowTop += rowHeight + ROW_SPACING;
                x = 0;
                rowHeight = size.height;
            }
            rowRight = x + size.width;
            if (offsets)
                offsets[i] = { x, y: rowTop };
        }
        return rowTop + rowHeight;
    }

    // Tries every way to cut the blocks, in their order, into columnCount columns (every column at
    // least one block) and keeps the lowest one that fits in the available width.
    function split(sizes, columnCount, availableWidth, column, start, widthSoFar, heightSoFar, columnOf, best) {
        const count = sizes.length;
        const columnsLeft = columnCount - column;
        // The last column takes the rest; the others leave at least one block for every column after them.
        const minEnd = columnsLeft === 1 ? count : start + 1;
        const maxEnd = columnsLeft === 1 ? count : count - (columnsLeft - 1);

        let width = 0;
        for (let end = start + 1; end <= maxEnd; end++) {
            width = Math.max(width, sizes[end - 1].width);
            if (end < minEnd)
                continue;

            const totalWidth = widthSoFar + (column > 0 ? COLUMN_SPACING : 0) + width;
            if (totalWidth > availableWidth + 0.5)
                break; // a wider column will not fit either

            const height = Math.max(heightSoFar, columnHeight(sizes, start, end));
            if (height >= best.height - 0.5)
                continue; // this column alone is already too high

            for (let i = start; i < end; i++)
                columnOf[i] = column;

            if (columnsLeft === 1) {
                best.columnOf = columnOf.slice();
                best.height = height;
                best.columnCount = columnCount;
            }
            else
                split(sizes, columnCount, availableWidth, column + 1, end, totalWidth, height, columnOf, best);
        }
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

        // The most columns first: the first number of columns that fits wins. One column always
        // works, even when a block is wider than the dialog.
        const maxColumns = parseInt(container.dataset.maxColumns, 10) || DEFAULT_MAX_COLUMNS;
        const columnOf = new Array(sizes.length).fill(0);
        let best = { columnOf: new Array(sizes.length).fill(0), height: 0, columnCount: 1 };
        for (let columnCount = Math.min(sizes.length, maxColumns); columnCount >= 2; columnCount--) {
            const candidate = { columnOf: null, height: Infinity, columnCount: 0 };
            split(sizes, columnCount, availableWidth, 0, 0, 0, 0, columnOf, candidate);
            if (candidate.columnCount > 0) {
                best = candidate;
                break;
            }
        }

        const widths = new Array(best.columnCount).fill(0);
        sizes.forEach((size, i) => widths[best.columnOf[i]] = Math.max(widths[best.columnOf[i]], size.width));
        const lefts = [0];
        for (let c = 1; c < best.columnCount; c++)
            lefts.push(lefts[c - 1] + widths[c - 1] + COLUMN_SPACING);

        // The blocks of a column are consecutive, so every column is one range.
        const offsets = new Array(sizes.length);
        let height = 0;
        for (let start = 0; start < sizes.length;) {
            let end = start;
            while (end < sizes.length && best.columnOf[end] === best.columnOf[start])
                end++;
            height = Math.max(height, columnHeight(sizes, start, end, offsets));
            start = end;
        }

        blocks.forEach((block, i) => {
            const left = lefts[best.columnOf[i]] + offsets[i].x;
            let top = offsets[i].y;
            for (const el of block.elements) {
                // left/top place the margin box; the margin itself is added by the browser.
                el.style.left = left + 'px';
                el.style.top = top + 'px';
                top += el._flowSize.height + ROW_SPACING;
            }
        });

        container.style.height = Math.max(0, height) + 'px';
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

    // Attach every .column-flow on the page, now and whenever Blazor adds one (another settings tab).
    let scanPending = false;
    function scan() {
        scanPending = false;
        for (const el of document.querySelectorAll('.column-flow'))
            attach(el);
    }

    function scheduleScan() {
        if (scanPending)
            return;
        scanPending = true;
        requestAnimationFrame(scan);
    }

    function start() {
        new MutationObserver(scheduleScan).observe(document.body, { childList: true, subtree: true });
        scheduleScan();
    }

    if (document.body)
        start();
    else
        document.addEventListener('DOMContentLoaded', start);

    window.columnFlow = { attach };
})();
