// .NET owns the component tree and event handlers; this module only bridges the DOM.
export async function runSquare(dotnet, root = document.getElementById("app")) {
    if (!root) throw new Error("Square mount container was not found.");
    const runtime = await dotnet.create();
    let pendingUpdate = null;
    let scheduled = false;
    let disposed = false;
    const style = document.createElement("style");
    style.dataset.squareCss = "true";
    document.head.append(style);

    function applyUpdate(bodyHtml, css) {
        pendingUpdate = { bodyHtml, css };
        if (scheduled) return;
        scheduled = true;
        // Commit after the browser completes activation and its input/change events.
        // A microtask can run between event listeners, before that activation completes.
        setTimeout(() => {
            scheduled = false;
            if (disposed) return;
            const update = pendingUpdate;
            pendingUpdate = null;
            const active = document.activeElement;
            const focused = root.contains(active) ? active.closest("[data-square-id]")?.dataset.squareId : null;
            const start = active?.selectionStart ?? null;
            const end = active?.selectionEnd ?? null;
            const direction = active?.selectionDirection ?? "none";
            const windowScroll = [window.scrollX, window.scrollY];
            const scroll = new Map();
            for (const element of root.querySelectorAll("[data-square-id]")) {
                if (element.scrollLeft || element.scrollTop)
                    scroll.set(element.dataset.squareId, [element.scrollLeft, element.scrollTop]);
            }

            root.innerHTML = update.bodyHtml;
            style.textContent = update.css;
            for (const [id, position] of scroll) {
                const element = root.querySelector(`[data-square-id="${id}"]`);
                if (element) [element.scrollLeft, element.scrollTop] = position;
            }
            if (focused) {
                const element = root.querySelector(`[data-square-id="${focused}"]`);
                const focusTarget = element?.matches("input,textarea,select,button,a[href]")
                    ? element : element?.querySelector("input,textarea,select,button,a[href]");
                focusTarget?.focus({ preventScroll: true });
                if (start !== null && typeof focusTarget?.setSelectionRange === "function")
                    focusTarget.setSelectionRange(start, end, direction);
            }
            window.scrollTo(...windowScroll);
        });
    }

    runtime.setModuleImports("square-dom", { applyUpdate });
    const exports = await runtime.getAssemblyExports("Square.Hosting.WebAssembly");
    const host = exports.Square.Hosting.WebAssembly.SquareWebAssemblyHost;
    const controller = new AbortController();
    for (const type of ["click", "input", "change"]) {
        root.addEventListener(type, event => {
            const target = event.target instanceof Element ? event.target : null;
            const squareTarget = target?.closest("[data-square-id]");
            const listener = target?.closest(`[data-square-events~="${type}"]`);
            if (!squareTarget || !listener || !root.contains(listener)) return;
            const valueTarget = target.matches("input,textarea,select") ? target
                : squareTarget.matches("input,textarea,select") ? squareTarget : null;
            try {
                // Square controls perform their own activation in C#; HTML hosts use the browser's.
                const prevented = host.Dispatch(Number(squareTarget.dataset.squareId), type,
                    valueTarget?.value ?? null,
                    valueTarget instanceof HTMLInputElement ? String(valueTarget.checked) : null);
                if (prevented || (type === "click" && !squareTarget.hasAttribute("data-square-html") && !target.closest("a[href]")))
                    event.preventDefault();
            } catch (error) {
                root.dataset.squareInteractionError = "true";
                console.error(error);
            }
        }, { capture: true, signal: controller.signal });
    }

    function dispose() {
        if (disposed) return;
        controller.abort();
        host.Unmount();
        disposed = true;
        root.replaceChildren();
        style.remove();
        window.removeEventListener("pagehide", onPageHide);
    }
    function onPageHide(event) {
        if (!event.persisted) dispose();
    }
    window.addEventListener("pagehide", onPageHide);
    try {
        await runtime.runMain();
        root.dataset.squareRuntime = "wasm";
    } catch (error) {
        dispose();
        throw error;
    }
    return { refresh: () => host.Refresh(), dispose };
}
