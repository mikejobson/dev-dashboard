// The keyboard and backdrop half of every dialog (Components/Shared/Modal.razor). Focus moves into the dialog
// when it opens and stays there while it is open; Escape asks the server to close it; focus goes back to what
// had it before. A press on the backdrop closes the dialog only when it started and ended on the backdrop and
// nothing in the dialog has been typed in or changed. Nothing here does anything else: closing is the
// server's decision, and every button in a dialog is one the server rendered.

const FOCUSABLE = 'a[href], button:not([disabled]), input:not([disabled]):not([type="hidden"]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])';

// Open dialogs, innermost last. Only the innermost one answers keys.
const stack = [];

const top = () => stack[stack.length - 1];

// The command palette has its own focus handling; a dialog leaves it alone if it opens on top.
const inPalette = (node) => node instanceof Element && node.closest('.cmdk') !== null;

function focusables(dialog) {
    return Array.from(dialog.querySelectorAll(FOCUSABLE)).filter((el) => el.offsetParent !== null || el === document.activeElement);
}

function requestClose(entry) {
    entry.host.invokeMethodAsync('RequestClose').catch(() => { });
}

function onKeyDown(event) {
    const entry = top();
    if (!entry || inPalette(event.target)) {
        return;
    }

    if (event.key === 'Escape') {
        event.preventDefault();
        event.stopPropagation();
        requestClose(entry);
        return;
    }

    if (event.key !== 'Tab') {
        return;
    }

    const list = focusables(entry.dialog);
    if (list.length === 0) {
        event.preventDefault();
        entry.dialog.focus();
        return;
    }

    const first = list[0];
    const last = list[list.length - 1];
    const active = document.activeElement;
    const inside = entry.dialog.contains(active);
    if (event.shiftKey && (!inside || active === first || active === entry.dialog)) {
        event.preventDefault();
        last.focus();
    } else if (!event.shiftKey && (!inside || active === last)) {
        event.preventDefault();
        first.focus();
    }
}

// Focus that lands outside the dialog (a click on the backdrop, a screen reader moving on) is brought back.
function onFocusIn(event) {
    const entry = top();
    if (entry && !entry.dialog.contains(event.target) && !inPalette(event.target)) {
        entry.dialog.focus({ preventScroll: true });
    }
}

export function open(backdrop, host) {
    const dialog = backdrop?.querySelector('[role="dialog"]');
    if (!dialog) {
        return;
    }

    const entry = {
        backdrop,
        dialog,
        host,
        returnTo: document.activeElement,
        edited: false,
        pressedBackdrop: false,
    };
    entry.onEdit = () => { entry.edited = true; };
    entry.onPointerDown = (event) => { entry.pressedBackdrop = event.target === backdrop; };
    entry.onClick = (event) => {
        // A press that started inside (selecting text, say) and ended out here is not a click on the backdrop.
        const close = event.target === backdrop && entry.pressedBackdrop && !entry.edited;
        entry.pressedBackdrop = false;
        if (close) {
            requestClose(entry);
        }
    };

    dialog.addEventListener('input', entry.onEdit);
    dialog.addEventListener('change', entry.onEdit);
    backdrop.addEventListener('pointerdown', entry.onPointerDown);
    backdrop.addEventListener('click', entry.onClick);

    if (stack.length === 0) {
        document.addEventListener('keydown', onKeyDown, true);
        document.addEventListener('focusin', onFocusIn);
    }
    stack.push(entry);

    // A field marked autofocus gets the focus; otherwise the dialog itself, so its heading is read out and
    // Enter cannot confirm anything by accident.
    const start = dialog.querySelector('[autofocus], [data-autofocus]');
    (start ?? dialog).focus();
}

export function close(backdrop) {
    const index = stack.findIndex((e) => e.backdrop === backdrop);
    if (index < 0) {
        return;
    }

    const [entry] = stack.splice(index, 1);
    entry.dialog.removeEventListener('input', entry.onEdit);
    entry.dialog.removeEventListener('change', entry.onEdit);
    entry.backdrop.removeEventListener('pointerdown', entry.onPointerDown);
    entry.backdrop.removeEventListener('click', entry.onClick);

    if (stack.length === 0) {
        document.removeEventListener('keydown', onKeyDown, true);
        document.removeEventListener('focusin', onFocusIn);
    }

    const active = document.activeElement;
    const focusLost = !active || active === document.body || !document.contains(active) || entry.dialog.contains(active);
    if (focusLost && entry.returnTo instanceof HTMLElement && document.contains(entry.returnTo)) {
        entry.returnTo.focus();
    } else if (stack.length > 0) {
        top().dialog.focus();
    }
}
