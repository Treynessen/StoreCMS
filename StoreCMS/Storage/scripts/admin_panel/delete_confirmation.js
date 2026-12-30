const adminDeletionHandlers = new Map();

function registerAdminDeletion(pageId, responseHandler, validationErrorHandler) {
    adminDeletionHandlers.set(String(pageId), { responseHandler, validationErrorHandler });
}

(function () {
    const descriptions = {
        category: ['категории', 'категорию', 'Вместе с ней будут удалены её товары и связанные изображения.'],
        product: ['товара', 'товар', 'Будут удалены изображения этого товара.'],
        'product-image': ['изображения товара', 'изображение товара', 'Будут удалены его производные копии. Оставшиеся изображения могут быть переименованы.'],
        page: ['страницы', 'страницу', 'Подчинённые страницы и категории будут перенесены на уровень выше, их адреса могут измениться.'],
        template: ['шаблона', 'шаблон', 'Страницы, использующие этот шаблон, будут отвязаны от него.'],
        feed: ['фида', 'фид'],
        chunk: ['чанка', 'чанк', 'Ссылки на него в шаблонах и других чанках сохранятся, содержимое удалённого чанка станет недоступно.'],
        file: ['файла', 'файл'],
        'file-image': ['файла', 'файл', 'Будут удалены производные копии изображения.'],
        folder: ['папки', 'папку', 'Будут удалены все вложенные файлы и папки.'],
        redirection: ['перенаправления', 'перенаправление', 'Это правило перенаправления перестанет действовать.'],
        synonym: ['синонима', 'синоним', 'Поиск перестанет использовать этот синоним.'],
        user: ['пользователя', 'пользователя', 'Будут удалены его активные сессии и записи действий, хранящиеся в базе данных.'],
        'user-type': ['типа пользователя', 'тип пользователя', 'Удаление возможно, только если этот тип никому не назначен.'],
        'safety-backup': ['страховочной копии', 'страховочную копию']
    };
    const dialog = document.getElementById('admin-delete-confirmation');
    const title = document.getElementById('admin-delete-title');
    const message = document.getElementById('admin-delete-message');
    const cancel = dialog.querySelector('.delete-confirmation-cancel');
    const confirm = dialog.querySelector('.delete-confirmation-confirm');
    let pending = null;

    document.addEventListener('click', function (event) {
        const trigger = event.target.closest('[data-delete-action]');
        if (!trigger || !trigger.form) return;
        event.preventDefault();

        const pageId = trigger.dataset.deleteAction;
        const description = Object.hasOwn(descriptions, trigger.dataset.deleteKind)
            ? descriptions[trigger.dataset.deleteKind] : null;
        const handlers = adminDeletionHandlers.get(pageId);
        if (dialog.open || trigger.disabled || !description || !handlers) return;
        if (!trigger.form.checkValidity()) {
            handlers.validationErrorHandler?.(trigger.form);
            return;
        }

        openConfirmation(trigger, description, trigger.dataset.deleteName, () => {
            if (trigger.form) sendAdminPanelData('DELETE', trigger.form, handlers.responseHandler, handlers.validationErrorHandler, 200, pageId);
        });
    });

    function openConfirmation(trigger, description, name, submit) {
        if (dialog.open || trigger.disabled) return;
        const [titleType, objectType, consequence] = description;
        title.textContent = 'Удаление ' + titleType;
        message.textContent = [
            'Вы действительно хотите удалить ' + objectType + ' «' + name + '»?',
            consequence,
            'Это действие нельзя отменить.'
        ].filter(Boolean).join(' ');
        pending = { trigger, submit };
        dialog.showModal();
        cancel.focus();
    }

    window.confirmSafetyBackupDeletion = (trigger, name, submit) =>
        openConfirmation(trigger, descriptions['safety-backup'], name, submit);

    cancel.addEventListener('click', () => dialog.close());
    dialog.addEventListener('close', function () {
        if (dialog.open || !pending) return;
        pending.trigger.focus({ preventScroll: true });
        pending = null;
    });
    confirm.addEventListener('click', function () {
        if (!dialog.open || !pending) return;
        const { trigger, submit } = pending;
        pending = null;
        dialog.close();
        trigger.focus({ preventScroll: true });
        if (!trigger.isConnected || trigger.disabled) return;
        submit();
    });
})();
