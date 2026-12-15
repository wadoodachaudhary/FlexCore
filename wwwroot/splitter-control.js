export function measureSplitter(rootEl, vertical) {
    if (!rootEl) return 0;
    const style = rootEl.ownerDocument.defaultView.getComputedStyle(rootEl);
    return (vertical ? rootEl.clientWidth : rootEl.clientHeight)
        - (parseFloat(vertical ? style.paddingLeft : style.paddingTop) || 0)
        - (parseFloat(vertical ? style.paddingRight : style.paddingBottom) || 0);
}

const splitterPreviews = new WeakMap();
// Shrink-to-content panes seen at the size of their content; kept across re-attachment.
const contentSized = new WeakSet();

// A shrink-to-content pane's drawn size and the size its content allows, in layout pixels.
// A pane drawn smaller than its ceiling, and not merely squeezed there by its container, takes its size
// from its content and is remembered as such. That content can narrow with the pane afterwards (a grid
// that scrolls inside it) and then reports only the pane's own size, so once the ceiling binds such a
// pane is measured with the ceiling lifted. Each such measurement is one synchronous layout: nothing is
// painted in between, and what was scrolled in the pane is put back. Content that fills whatever it is
// given is never recognised and keeps its scroll size as the limit.
function readShrinkPane(root, primary, vertical, container, measure) {
    const win = root.ownerDocument.defaultView;
    const rootRect = root.getBoundingClientRect();
    const scale = (vertical ? rootRect.width / root.offsetWidth : rootRect.height / root.offsetHeight) || 1;
    const size = () => { const rect = primary.getBoundingClientRect(); return (vertical ? rect.width : rect.height) / scale; };
    // The pane's size with one inline style changed for the length of the measurement.
    const sizeWith = (property, value) => {
        const scrolled = [];
        for (const el of [primary, ...primary.querySelectorAll('*')])
            if (el.scrollLeft || el.scrollTop) scrolled.push([el, el.scrollLeft, el.scrollTop]);
        const saved = primary.style[property];
        primary.style[property] = value;
        const result = size();
        primary.style[property] = saved;
        for (const [el, left, top] of scrolled) { el.scrollLeft = left; el.scrollTop = top; }
        return result;
    };
    const ceiling = vertical ? 'maxWidth' : 'maxHeight';
    const computed = win.getComputedStyle(primary)[ceiling];
    const limit = computed.endsWith('%') ? parseFloat(computed) * container / 100 : parseFloat(computed);
    const below = value => value > 0 && !(value >= limit - 0.5);
    const current = size();
    let content = vertical ? primary.scrollWidth : primary.scrollHeight;
    if (below(current)) {
        // A pane its container has squeezed springs back to the ceiling once it may not shrink.
        if (!contentSized.has(root) && below(sizeWith('flexShrink', '0'))) contentSized.add(root);
    } else if (measure && contentSized.has(root)) content = Math.max(content, sizeWith(ceiling, 'none'));
    const known = contentSized.has(root);
    return { current, content: known ? Math.max(content, current) : content, known };
}

// For the keyboard: [drawn size, content size] of a shrink-to-content pane in the splitter's own unit.
export function measureShrinkPane(root, vertical, proportional) {
    const primary = root?.querySelector(':scope > .fx-splitter-primary');
    const container = measureSplitter(root, vertical);
    if (!primary || container <= 0) return null;
    const pane = readShrinkPane(root, primary, vertical, container, true);
    const unit = proportional ? container / 100 : 1;
    // Only a pane known by its content has a content size to stop at; 0 leaves the keyboard unlimited.
    return [pane.current / unit, pane.known ? pane.content / unit : 0];
}

export function disableSplitterPreview(root) {
    splitterPreviews.get(root)?.dispose();
    splitterPreviews.delete(root);
}

// Drag only a guide. Existing pane/table DOM stays untouched until pointerup;
// no pointer-move event is dispatched to Blazor's document listener.
export function enableSplitterPreview(root, dotNetRef, options, revision) {
    if (!root || !dotNetRef) return;
    disableSplitterPreview(root);
    const bar = root.querySelector(':scope > .fx-splitter-bar');
    const primary = root.querySelector(':scope > .fx-splitter-primary');
    if (!bar || !primary) return;
    const doc = root.ownerDocument;
    const win = doc.defaultView;
    let drag = null, generation = 0, disposed = false;

    const resolve = (raw, fallback, container) => {
        if (raw == null || String(raw).trim() === '') return fallback;
        const match = String(raw).trim().match(/^(-?\d+(?:\.\d+)?)\s*(%|px)?$/i);
        if (!match) return fallback;
        const value = Number(match[1]), percent = match[2] === '%';
        if (percent === options.proportional) return value;
        return percent ? value * container / 100 : value / container * 100;
    };

    const paint = () => {
        if (!drag) return;
        drag.frame = 0;
        const position = drag.barPosition + (drag.next - drag.startSize) * drag.unitPx;
        drag.line.style.transform = options.vertical
            ? `translateX(${position}px)` : `translateY(${position}px)`;
    };
    const update = event => {
        const coordinate = options.vertical ? event.clientX : event.clientY;
        drag.next = Math.max(drag.min, Math.min(drag.max,
            drag.startSize + (coordinate - drag.startPointer) / drag.unitPx));
        if (!drag.frame) drag.frame = win.requestAnimationFrame(paint);
    };
    const stop = event => { event.preventDefault(); event.stopPropagation(); };
    const onMove = event => {
        if (!drag || event.pointerId !== drag.pointerId) return;
        stop(event);
        update(event);
        // The button is already up but no pointerup reached us (it can be coalesced away, or
        // lost with the capture): the user released here, so land the pane here.
        if (event.pointerType === 'mouse' && !(event.buttons & 1)) finish(true, 'button released');
    };
    const onUp = event => {
        if (!drag || event.pointerId !== drag.pointerId) return;
        stop(event);
        update(event); // Include the final position even if its animation frame has not run.
        finish(true);
    };
    const onCancel = event => {
        if (drag && (!event.pointerId || event.pointerId === drag.pointerId)) finish(false, event.type);
    };
    // Capture can be lost without a release (the bar re-rendered, a native gesture): the
    // document listeners keep tracking the pointer, so re-take it and carry on.
    const onLostCapture = event => {
        if (!drag || event.pointerId !== drag.pointerId) return;
        try { bar.setPointerCapture(drag.pointerId); } catch { }
    };
    const onKey = event => {
        if (event.key === 'Escape' && drag) { stop(event); finish(false, 'escape'); }
    };
    const onVisibility = () => { if (doc.hidden) finish(false, 'page hidden'); };
    const cancel = event => finish(false, event && event.type);
    // Only a scroll that moves the splitter itself (the document or an ancestor) invalidates
    // the guide; a grid scrolling inside a pane — common while a page is still loading — does not.
    const onScroll = event => {
        const target = event.target;
        if (target === doc || target === win || (target instanceof Element && target !== root && target.contains(root)))
            finish(false, 'scroll');
    };
    const finish = (commit, reason) => {
        if (!drag) return;
        const current = drag;
        drag = null;
        if (!commit && reason && reason !== 'escape') console.debug('fx-splitter: drag cancelled (' + reason + ')');
        win.cancelAnimationFrame(current.frame);
        current.observer.disconnect();
        current.overlay.remove();
        delete root.dataset.fxSplitterDragging;
        doc.removeEventListener('pointermove', onMove, true);
        doc.removeEventListener('pointerup', onUp, true);
        doc.removeEventListener('pointercancel', onCancel, true);
        doc.removeEventListener('keydown', onKey, true);
        doc.removeEventListener('visibilitychange', onVisibility);
        win.removeEventListener('blur', cancel);
        win.removeEventListener('resize', cancel);
        win.removeEventListener('scroll', onScroll, true);
        bar.removeEventListener('lostpointercapture', onLostCapture);
        try { bar.releasePointerCapture(current.pointerId); } catch { }
        if (!commit || !root.isConnected || Math.abs(current.next - current.startSize) < 0.01) return;

        const oldStyle = primary.getAttribute('style');
        const basis = `${current.next}${options.proportional ? '%' : 'px'}`;
        if (options.shrinkPrimaryToContent)
            primary.style[options.vertical ? 'maxWidth' : 'maxHeight'] = basis;
        else primary.style.flexBasis = basis;
        const committedStyle = primary.getAttribute('style');
        const request = generation;
        const rollback = () => {
            if (!disposed && request === generation && root.isConnected
                && primary.getAttribute('style') === committedStyle) {
                if (oldStyle == null) primary.removeAttribute('style');
                else primary.setAttribute('style', oldStyle);
            }
        };
        try {
            Promise.resolve(dotNetRef.invokeMethodAsync('CommitSplitterResizeAsync', current.next, current.container, revision))
                .then(accepted => { if (accepted === false) rollback(); }, rollback);
        } catch { rollback(); }
    };

    const onDown = event => {
        if (options.disabled || event.button !== 0 || !event.isPrimary) return;
        stop(event);
        if (drag) finish(false, 'new drag');
        generation++;
        const rect = root.getBoundingClientRect(), paneRect = primary.getBoundingClientRect();
        const barRect = bar.getBoundingClientRect();
        const vertical = options.vertical;
        const scale = (vertical ? rect.width / root.offsetWidth : rect.height / root.offsetHeight) || 1;
        const container = measureSplitter(root, vertical);
        if (container <= 0) return;
        const unitPx = scale * (options.proportional ? container / 100 : 1);
        const startSize = (vertical ? paneRect.width : paneRect.height) / unitPx;
        const min = resolve(options.minPrimary, options.proportional ? 0 : Math.max(0, options.minPrimarySize), container);
        let max = resolve(options.maxPrimary, options.proportional ? 100 : Math.max(min, options.maxPrimarySize), container);
        const floor = resolve(options.minSecondary, NaN, container);
        if (Number.isFinite(floor)) max = Math.min(max,
            (options.proportional ? 100 : container) - floor - (vertical ? barRect.width : barRect.height) / unitPx);
        // Content that follows the bar (a grid scaling its columns) is not a limit.
        if (options.shrinkPrimaryToContent && !options.contentFollowsSize) {
            const contentSize = readShrinkPane(root, primary, vertical, container, true).content;
            if (contentSize > 0) max = Math.min(max, options.proportional ? contentSize / container * 100 : contentSize);
        }
        max = Math.max(min, max);

        const overlay = doc.createElement('div'), line = doc.createElement('div');
        overlay.className = `fx-splitter-preview${vertical ? '' : ' fx-splitter-preview-horizontal'}`;
        line.className = 'fx-splitter-guide';
        // The temporary body overlay must retain the component's scoped CSS as well
        // as working in hosts that load only fx-shared.css.
        for (const name of root.getAttributeNames().filter(name => name.startsWith('b-'))) {
            overlay.setAttribute(name, ''); line.setAttribute(name, '');
        }
        overlay.setAttribute('aria-hidden', 'true');
        if (vertical) {
            line.style.top = `${rect.top}px`; line.style.height = `${rect.height}px`;
        } else {
            line.style.left = `${rect.left}px`; line.style.width = `${rect.width}px`;
        }
        overlay.appendChild(line); doc.body.appendChild(overlay);
        const observer = new MutationObserver(() => { if (!root.isConnected) finish(false, 'splitter removed'); });
        drag = { overlay, line, observer, frame: 0, min, max, unitPx, container,
            startSize, next: startSize, pointerId: event.pointerId,
            startPointer: vertical ? event.clientX : event.clientY,
            barPosition: vertical ? barRect.left + barRect.width / 2 : barRect.top + barRect.height / 2 };
        root.dataset.fxSplitterDragging = '1';
        paint();
        observer.observe(doc.documentElement, { childList: true, subtree: true });
        doc.addEventListener('pointermove', onMove, true);
        doc.addEventListener('pointerup', onUp, true);
        doc.addEventListener('pointercancel', onCancel, true);
        doc.addEventListener('keydown', onKey, true);
        doc.addEventListener('visibilitychange', onVisibility);
        win.addEventListener('blur', cancel);
        win.addEventListener('resize', cancel);
        win.addEventListener('scroll', onScroll, true);
        bar.addEventListener('lostpointercapture', onLostCapture);
        try { bar.setPointerCapture(event.pointerId); } catch { }
    };
    const stopMouse = event => { if (!options.disabled && event.button === 0) stop(event); };
    // The pane is looked at when the bar is attached and when it takes the focus, so a pane the keyboard
    // narrows first is already known by its content when the pointer comes.
    const note = () => {
        if (disposed || !options.shrinkPrimaryToContent || !root.isConnected) return;
        const container = measureSplitter(root, options.vertical);
        if (container > 0) readShrinkPane(root, primary, options.vertical, container, false);
    };
    bar.addEventListener('pointerdown', onDown);
    bar.addEventListener('mousedown', stopMouse);
    bar.addEventListener('focus', note);
    win.requestAnimationFrame(note);
    splitterPreviews.set(root, { dispose: () => {
        disposed = true; generation++; finish(false, 'preview disabled');
        bar.removeEventListener('pointerdown', onDown);
        bar.removeEventListener('mousedown', stopMouse);
        bar.removeEventListener('focus', note);
    } });
}
