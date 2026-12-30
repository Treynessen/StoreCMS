async function waitForStoreCmsWorker(destination, generation) {
    const deadline = performance.now() + 90000;
    let interval = 2000;
    for (let remaining = deadline - performance.now(); remaining > 0; remaining = deadline - performance.now()) {
        await new Promise(resolve => setTimeout(resolve, Math.min(interval, remaining)));
        remaining = deadline - performance.now();
        if (remaining <= 0) break;
        try {
            const probe = await fetch(destination, {
                cache: 'no-store', redirect: 'error',
                signal: AbortSignal.timeout(Math.ceil(Math.min(4000, remaining)))
            });
            const current = probe.headers.get('X-StoreCMS-Engine-Generation');
            await probe.body?.cancel();
            if (probe.ok && current && current !== generation) return true;
        } catch {
            // [Комментарий ИИ-агента]: Недоступность ожидаема при смене рабочего процесса.
        }
        interval = Math.min(interval + 1000, 5000);
    }
    return false;
}

(() => {
    const button = document.getElementById('restart-engine-button');
    const dialog = document.getElementById('restart-engine-dialog');
    if (!button || !dialog) return;
    const message = document.getElementById('restart-engine-message');
    const returnLink = document.getElementById('restart-engine-return');
    const cancel = dialog.querySelector('.delete-confirmation-cancel');
    const confirm = dialog.querySelector('.delete-confirmation-confirm');
    const actions = dialog.querySelector('.delete-confirmation-actions');
    const generationHeader = 'X-StoreCMS-Engine-Generation';
    const generation = button.dataset.generation;
    let busy = false;

    button.addEventListener('click', () => dialog.showModal());
    cancel.addEventListener('click', () => {
        if (!busy) dialog.close();
    });
    dialog.addEventListener('cancel', event => {
        if (busy) event.preventDefault();
    });

    function showCloseControl() {
        busy = false;
        confirm.hidden = true;
        cancel.textContent = dialog.dataset.close;
        actions.style.removeProperty('display');
        message.style.removeProperty('margin-bottom');
        cancel.focus();
    }

    confirm.addEventListener('click', async () => {
        if (button.disabled) return;
        busy = true;
        button.disabled = true;
        actions.style.display = 'none';
        message.style.marginBottom = '0';
        message.tabIndex = -1;
        message.focus();
        try {
            const token = document.querySelector('#save-settings input[name="__RequestVerificationToken"]').value;
            const response = await fetch(button.dataset.adminUrl, {
                method: 'POST',
                headers: { [generationHeader]: generation },
                body: new URLSearchParams({ pageID: button.dataset.pageId, __RequestVerificationToken: token }),
                redirect: 'error',
                signal: AbortSignal.timeout(10000)
            });
            const result = await response.json().catch(() => ({}));
            if (response.status !== 202) {
                message.textContent = result.error === 'engine_restart_unavailable'
                    ? dialog.dataset.unavailable : dialog.dataset.failed;
                showCloseControl();
                return;
            }
            const destination = new URL(result.returnUrl, location.origin);
            if (!result.returnUrl || destination.origin !== location.origin) throw new Error();
            message.textContent = dialog.dataset.waiting;

            if (await waitForStoreCmsWorker(destination, generation)) {
                location.assign(destination);
                return;
            }
            returnLink.href = destination.href;
            returnLink.hidden = false;
            message.textContent = dialog.dataset.timeout;
            showCloseControl();
        } catch {
            message.textContent = dialog.dataset.failed;
            showCloseControl();
        }
    });
})();
