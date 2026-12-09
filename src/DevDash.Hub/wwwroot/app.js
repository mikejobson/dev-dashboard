// Copy-to-clipboard for any element with a data-copy attribute. Delegated, so it keeps working
// as Blazor re-renders the page. This file only ever copies text; nothing here runs a command.
document.addEventListener('click', async (event) => {
    const button = event.target.closest('[data-copy]');
    if (!button) {
        return;
    }

    const text = button.getAttribute('data-copy');
    try {
        await navigator.clipboard.writeText(text);
    } catch {
        const area = document.createElement('textarea');
        area.value = text;
        area.style.position = 'fixed';
        area.style.opacity = '0';
        document.body.appendChild(area);
        area.select();
        document.execCommand('copy');
        area.remove();
    }

    // The label to go back to is kept on the button, so a second click while it says "Copied" does not
    // make "Copied" the label for good; each click restarts the one timer.
    if (!button.classList.contains('copied')) {
        button.dataset.copyLabel = button.textContent;
    }
    clearTimeout(timers.get(button));
    button.classList.add('copied');
    button.textContent = 'Copied';
    timers.set(button, setTimeout(() => {
        timers.delete(button);
        button.classList.remove('copied');
        button.textContent = button.dataset.copyLabel ?? button.textContent;
        delete button.dataset.copyLabel;
    }, 1400));
});

// The pending "back to the label" timer of each button that says "Copied".
const timers = new WeakMap();
