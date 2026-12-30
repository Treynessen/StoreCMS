(() => {
    const root = document.getElementById('database-restore');
    const check = document.getElementById('database-backup-check');
    const file = document.getElementById('database-backup-file');
    const checkButton = check.querySelector('button[type="submit"]');
    const cancelCheck = document.getElementById('database-backup-cancel');
    const status = document.getElementById('database-restore-status');
    const verified = document.getElementById('database-backup-verified');
    const warning = document.getElementById('database-backup-warning');
    const open = document.getElementById('database-restore-open');
    const dialog = document.getElementById('database-restore-dialog');
    const title = document.getElementById('database-restore-dialog-title');
    const consequences = document.getElementById('database-restore-consequences');
    const waiting = document.getElementById('database-restore-waiting');
    const outcome = document.getElementById('database-restore-result');
    const outcomeMessage = document.getElementById('database-restore-result-message');
    const outcomeClose = document.getElementById('database-restore-result-close');
    const crossInstallation = document.getElementById('database-restore-cross-installation');
    const clearsFeeds = document.getElementById('database-restore-clears-feeds');
    const confirm = document.getElementById('database-restore-confirm');
    const password = document.getElementById('database-restore-password');
    const legacy = document.getElementById('database-restore-legacy');
    const productBlock = document.getElementById('database-restore-product-block');
    const progress = document.getElementById('database-restore-progress');
    const close = confirm.querySelector('.delete-confirmation-cancel');
    const login = document.getElementById('database-restore-login');
    const list = document.getElementById('database-safety-list');
    const listStatus = document.getElementById('database-safety-status');
    const rowTemplate = document.getElementById('database-safety-row');
    const download = document.getElementById('database-safety-download');
    const csrf = download.elements.namedItem('__RequestVerificationToken').value;
    const adminUrl = new URL(root.dataset.adminUrl, location.origin);
    const connectionError = 'Связь с сервером прервана. Проверьте состояние сайта перед повторной операцией.';
    let attempt;
    let lease;
    let deadline;
    let busy = false;

    const formatDate = value => new Intl.DateTimeFormat('ru-RU', {
        dateStyle: 'medium', timeStyle: 'medium'
    }).format(new Date(value));

    function formatBytes(value) {
        const unit = value >= 1048576 ? 1048576 : value >= 1024 ? 1024 : 1;
        return new Intl.NumberFormat('ru-RU', { maximumFractionDigits: 2 }).format(value / unit)
            + (unit === 1048576 ? ' МиБ' : unit === 1024 ? ' КиБ' : ' Б');
    }

    function url(operation, id) {
        const target = new URL(root.dataset.endpoint, location.origin);
        target.searchParams.set('operation', operation);
        if (id) target.searchParams.set('id', id);
        return target;
    }

    async function call(operation, id, options = {}) {
        const headers = { 'X-CSRF-TOKEN': csrf, ...options.headers };
        const response = await fetch(url(operation, id), { ...options, headers, method: 'POST', redirect: 'error' });
        const result = await response.json().catch(() => ({}));
        return { response, result };
    }

    function controls() {
        checkButton.disabled = !!attempt || busy;
        file.disabled = !!attempt || busy;
        cancelCheck.hidden = !attempt && !lease;
        cancelCheck.disabled = busy;
        open.disabled = !lease || busy || root.dataset.restartReady !== 'true';
        verified.hidden = !lease;
    }

    function release() {
        clearTimeout(deadline);
        const id = attempt?.id ?? lease?.id;
        attempt?.abort.abort();
        attempt = undefined;
        lease = undefined;
        controls();
        return id ? call('cancel', id).catch(() => {}) : Promise.resolve();
    }

    cancelCheck.addEventListener('click', async () => {
        await release();
        status.textContent = 'Проверка отменена. Выберите файл для новой проверки.';
    });
    file.addEventListener('change', () => {
        if (lease) void release();
        status.textContent = '';
    });

    check.addEventListener('submit', async event => {
        event.preventDefault();
        if (attempt || busy || !file.files.length) return;
        const chosen = file.files[0];
        await release();
        if (attempt || busy) return;
        if (chosen.size > 128 * 1024 * 1024) {
            status.textContent = 'Файл превышает лимит 128 МиБ.';
            return;
        }
        const current = { id: crypto.randomUUID().replaceAll('-', ''), abort: new AbortController() };
        attempt = current;
        controls();
        status.textContent = 'Загружаем и проверяем резервную копию…';
        try {
            const body = new FormData();
            body.append('backup', chosen);
            const { response, result } = await call('validate', current.id, { body, signal: current.abort.signal });
            if (attempt !== current) return;
            if (!response.ok) {
                status.textContent = result.message || (response.status === 413 ? 'Файл превышает лимит HTTP-загрузки.' : connectionError);
                return;
            }
            lease = result;
            const values = {
                ...result, bytes: formatBytes(result.bytes), createdUtc: formatDate(result.createdUtc)
            };
            for (const field of verified.querySelectorAll('[data-field]'))
                field.textContent = values[field.dataset.field];
            warning.hidden = !result.missingVisitedPages;
            warning.textContent = result.missingVisitedPages
                ? 'Исторических посещений удалённых страниц: ' + result.missingVisitedPages + '.' : '';
            status.textContent = 'Копия проверена. Срок действия проверки — ' + result.minutes + ' мин.';
            deadline = setTimeout(() => {
                if (!lease || busy) return;
                void release();
                status.textContent = 'Срок проверки истёк. Проверьте файл заново.';
            }, result.minutes * 60000);
        } catch {
            if (attempt === current) status.textContent = connectionError;
        } finally {
            if (attempt === current) attempt = undefined;
            controls();
        }
    });

    open.addEventListener('click', () => {
        crossInstallation.hidden = lease?.crossInstallation !== true;
        clearsFeeds.hidden = lease?.clearsFeeds !== true;
        legacy.hidden = lease?.version !== 1;
        productBlock.disabled = legacy.hidden;
        productBlock.value = '';
        password.value = '';
        progress.textContent = '';
        login.hidden = true;
        title.textContent = 'Восстановить базу данных?';
        consequences.hidden = false;
        confirm.hidden = false;
        outcome.hidden = true;
        outcomeMessage.textContent = '';
        dialog.showModal();
    });

    close.addEventListener('click', () => { if (!busy) dialog.close(); });
    outcomeClose.addEventListener('click', () => dialog.close());
    dialog.addEventListener('cancel', event => { if (busy) event.preventDefault(); });
    dialog.addEventListener('close', () => { password.value = ''; productBlock.value = ''; });

    async function waitForWorker(confirmed) {
        const destination = new URL(adminUrl);
        if (await waitForStoreCmsWorker(destination, root.dataset.generation)) {
            if (confirmed) {
                location.assign(destination);
                return true;
            }
            outcomeMessage.textContent = 'Панель снова доступна. Войдите и проверьте результат восстановления.';
        } else {
            outcomeMessage.textContent = confirmed
                ? 'Данные восстановлены, но готовность нового процесса пока не подтверждена.'
                : 'Результат не подтверждён. Не повторяйте восстановление до проверки состояния сайта.';
        }
        login.href = destination.href;
        login.hidden = false;
        return false;
    }

    confirm.addEventListener('submit', async event => {
        event.preventDefault();
        if (busy || !lease) return;
        const id = lease.id;
        const selection = productBlock.files[0];
        if (selection && (!selection.size || selection.size > 4 * 1024 * 1024)) {
            progress.textContent = 'Для JSON v1 выберите подлинный непустой product_block.template размером до 4 МиБ.';
            return;
        }
        const restoreInput = {
            password: password.value, confirmed: true, crossInstallationConfirmed: lease.crossInstallation === true
        };
        password.value = '';
        lease = undefined;
        clearTimeout(deadline);
        busy = true;
        controls();
        title.textContent = 'Восстановление базы данных';
        consequences.hidden = true;
        confirm.hidden = true;
        waiting.hidden = false;
        waiting.focus();
        let navigating = false;
        try {
            if (selection) {
                try { restoreInput.legacyProductBlock = new TextDecoder('utf-8', { fatal: true }).decode(await selection.arrayBuffer()); }
                catch {
                    await call('cancel', id);
                    outcomeMessage.textContent = 'Не удалось прочитать исходник товарного блока в UTF-8. Проверьте файл заново.';
                    return;
                }
            }
            const { response, result } = await call('restore', id, {
                headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(restoreInput)
            });
            outcomeMessage.textContent = result.message || connectionError;
            if (response.status === 202) navigating = await waitForWorker(true);
            else if (!result.message && response.status >= 500) await waitForWorker(false);
            else await refreshSafety();
        } catch {
            outcomeMessage.textContent = connectionError;
            await waitForWorker(false);
        } finally {
            if (!navigating) {
                busy = false;
                waiting.hidden = true;
                outcome.hidden = false;
                outcomeClose.focus();
                status.textContent = 'Для новой попытки снова проверьте резервную копию.';
                controls();
            }
        }
    });

    async function refreshSafety() {
        try {
            const { response, result } = await call('list');
            if (!response.ok) {
                listStatus.textContent = result.message || connectionError;
                return;
            }
            list.replaceChildren();
            listStatus.textContent = 'Сохранено копий: ' + result.files.length + ' из ' + result.limit + '.';
            for (const backup of result.files) {
                const row = rowTemplate.content.firstElementChild.cloneNode(true);
                const label = formatDate(backup.createdUtc) + ' · ' + formatBytes(backup.bytes);
                row.querySelector('span').textContent = label;
                row.querySelector('[data-action="download"]').addEventListener('click', () => {
                    download.action = url('download');
                    download.elements.namedItem('id').value = backup.id;
                    download.submit();
                });
                const remove = row.querySelector('[data-action="delete"]');
                remove.disabled = backup.isProtected;
                if (backup.isProtected) {
                    remove.textContent = 'Защищена';
                } else {
                    remove.addEventListener('click', () => window.confirmSafetyBackupDeletion(remove, label, async () => {
                        remove.disabled = true;
                        try {
                            const { response, result } = await call('delete', backup.id);
                            if (response.ok) await refreshSafety();
                            else listStatus.textContent = result.message || connectionError;
                        } catch {
                            listStatus.textContent = connectionError;
                        } finally {
                            remove.disabled = false;
                        }
                    }));
                }
                list.append(row);
            }
        } catch {
            listStatus.textContent = connectionError;
        }
    }

    controls();
    void refreshSafety();
})();
