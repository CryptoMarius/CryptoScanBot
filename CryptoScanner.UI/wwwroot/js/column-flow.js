// Layout for the group boxes of a settings tab, the Photino twin of the Avalonia ColumnFlowPanel
// (CryptoScanner.Config/Controls/ColumnFlowPanel.cs) - keep the rules the same.
//
// The boxes are placed neatly next to and under each other. A block goes next to the previous box when there is room, or under the boxes of the line the previous box is
// on, never left of where that line starts; or at the left side under every box of that line, which
// starts a new line. When it fits nowhere, it starts a new line at the left side under everything.
// Free room higher up, right of the line, may be used too (a box there does not start a new line):
// the boxes are offered in their order, the exact height on the right does not matter. Of all the
// ways to place the boxes like that, the one with the lowest total height is used (of equally high
// ones the one that places the first boxes highest and most to the left).
//
// Consecutive children with the same data-flow-group form one block: they stay together, under each
// other, in their order (the group boxes of one strategy).
//
// Usage: give the container the class column-flow. Every such element on the page is attached
// automatically, also when Blazor renders it later; a screen only puts its group boxes in their
// logical order. window.columnFlow.attach(element) still works and is idempotent.
(function () {
    const COLUMN_SPACING = 10;
    const ROW_SPACING = 14;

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

    // Number of partial layouts kept per step of the search; plenty for the tens of boxes on a tab.
    const BEAM_WIDTH = 128;

    // The places a block of this size may go in a partial layout.
    function candidates(state, size, availableWidth) {
        const placed = state.placed;
        if (placed.length === 0)
            return [{ x: 0, y: 0 }];
        const result = [];
        const previousTop = placed[placed.length - 1].y;

        // On the current line: at its start, or right next to a box that is not left of it.
        const xs = [state.lineLeft, ...placed.map(r => r.x + r.width + COLUMN_SPACING).filter(x => x >= state.lineLeft)];
        for (const x of [...new Set(xs)]) {
            if (x + size.width > availableWidth + 0.5)
                continue;
            // Under every box that overlaps this horizontal range; free room higher up may be used.
            let y = 0;
            for (const r of placed)
                if (r.x < x + size.width && x < r.x + r.width)
                    y = Math.max(y, r.y + r.height + ROW_SPACING);
            result.push({ x, y });
        }

        // A new line at the left side, under every box of the current line.
        if (state.lineLeft > 0 && size.width <= availableWidth + 0.5) {
            let y = previousTop;
            placed.forEach((r, j) => {
                if (j >= state.lineStart || r.x < size.width)
                    y = Math.max(y, r.y + r.height + ROW_SPACING);
            });
            result.push({ x: 0, y });
        }

        // Nowhere else: a new line at the left side, under everything.
        if (result.length === 0)
            result.push({ x: 0, y: state.height + ROW_SPACING });
        return result;
    }

    function extend(state, size, position) {
        const placed = [...state.placed, { x: position.x, y: position.y, width: size.width, height: size.height }];
        let lineLeft = state.lineLeft, lineStart = state.lineStart;
        // A box that is not right next to the previous one starts a new line.
        const previous = state.placed[state.placed.length - 1];
        // A box that goes up into free room on the right fills a gap and keeps the line.
        if (!previous || (position.y > previous.y + 0.5 || position.x < previous.x + previous.width) && position.y >= previous.y - 0.5) {
            lineLeft = position.x;
            lineStart = placed.length - 1;
        }
        // Earlier boxes weigh more, so the first boxes get the highest and leftmost places.
        const score = state.score + (position.y * 4 + position.x) / placed.length;
        return { placed, lineLeft, lineStart, height: Math.max(state.height, position.y + size.height), score };
    }

    // The top left corner of every block ({x, y}) and the size of the whole layout.
    function place(sizes, availableWidth) {
        let states = [{ placed: [], lineLeft: 0, lineStart: 0, height: 0, score: 0 }];
        for (const size of sizes) {
            const next = [];
            for (const state of states)
                for (const position of candidates(state, size, availableWidth))
                    next.push(extend(state, size, position));
            // The lowest layouts first; of equally high ones the one with its boxes highest and most
            // to the left. Identical layouts reached in different ways are kept once.
            next.sort((a, b) => (Math.round(a.height) - Math.round(b.height)) || (a.score - b.score));
            const seen = new Set();
            states = [];
            for (const state of next) {
                const key = state.placed.map(r => Math.round(r.x) + ',' + Math.round(r.y)).join(';');
                if (seen.has(key))
                    continue;
                seen.add(key);
                states.push(state);
                if (states.length >= BEAM_WIDTH)
                    break;
            }
        }
        const best = states[0];
        return {
            positions: best.placed.map(r => ({ x: r.x, y: r.y })),
            width: best.placed.reduce((w, r) => Math.max(w, r.x + r.width), 0),
            height: best.height
        };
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

        const result = place(sizes, availableWidth);
        blocks.forEach((block, i) => {
            const left = result.positions[i].x;
            let top = result.positions[i].y;
            for (const el of block.elements) {
                // left/top place the margin box; the margin itself is added by the browser.
                el.style.left = left + 'px';
                el.style.top = top + 'px';
                top += el._flowSize.height + ROW_SPACING;
            }
        });

        const height = result.height;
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
