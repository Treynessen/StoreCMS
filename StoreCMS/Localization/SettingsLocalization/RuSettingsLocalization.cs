namespace Treynessen.Localization
{
    public class RuSettingsLocalization : ISettingsLocalization
    {
        public string AdminPanelSettings => "Настройки административной панели";
        public string AdminPanelAddress => "Адрес административной панели";
        public string ActiveAdminPanelAddress => "Действующий адрес";
        public string RestartForAdminPanelAddress => "Для применения нового адреса административной панели необходимо перезапустить движок.";
        public string RestartEngine => "Перезапустить движок";
        public string RestartEngineConfirmation => "Перезапустить движок? Сайт будет временно недоступен. Несохранённые изменения формы не применятся.";
        public string RestartEngineWaiting => "Движок перезапускается. Панель откроется автоматически, когда новый процесс будет готов.";
        public string RestartEngineUnavailable => "Управляемый перезапуск недоступен. Движок запущен напрямую.";
        public string RestartEngineFailed => "Не удалось подтвердить запрос перезапуска. Обновите страницу, чтобы проверить состояние панели.";
        public string RestartEngineTimeout => "Панель не ответила за 90 секунд. Попробуйте открыть её по сохранённому адресу.";
        public string CancelRestart => "Отмена";
        public string ConfirmRestart => "Перезапустить";
        public string AdminPathRecommendationTitle => "Рекомендация по безопасности";
        public string AdminPathRecommendationText => "Вы используете стандартный адрес административной панели /admin. Для снижения риска автоматизированных попыток входа рекомендуется изменить его в настройках движка.";
        public string DismissAdminPathRecommendation => "Не показывать снова";
        public string GoToSettings => "Перейти к настройкам";
        public string CloseAdminPathRecommendation => "Закрыть";
        public string PageName => "Настройки";

        public string AccessLevelSettings => "Настройка уровней доступа";
        public string AccessLevelToAdminPanel => "Уровень доступа к панели администратора";
        public string AccessLevelToGetVisitors => "Уровень доступа к получению посетителей";
        public string AccessLevelToGetVisitorActions => "Уровень доступа к получению действий посетителя";
        public string AccessLevelToPages => "Уровень доступа к списку страниц";
        public string AccessLevelToAddPage => "Уровень доступа к добавлению страницы";
        public string AccessLevelToEditPage => "Уровень доступа к изменению страницы";
        public string AccessLevelToDeletePage => "Уровень доступа к удалению страницы";
        public string AccessLevelToCategories => "Уровень доступа к списку категорий";
        public string AccessLevelToAddCategory => "Уровень доступа к добавлению категории";
        public string AccessLevelToEditCategory => "Уровень доступа к изменению категории";
        public string AccessLevelToDeleteCategory => "Уровень доступа к удалению категории";
        public string AccessLevelToCategoryProducts => "Уровень доступа к товарам категории";
        public string AccessLevelToAddProduct => "Уровень доступа к добавлению товара";
        public string AccessLevelToEditProduct => "Уровень доступа к изменению товара";
        public string AccessLevelToDeleteProduct => "Уровень доступа к удалению товара";
        public string AccessLevelToProductImages => "Уровень доступа к изображениям товара";
        public string AccessLevelToAddProductImage => "Уровень доступа к добавлению изображения товара";
        public string AccessLevelToDeleteProductImage => "Уровень доступа к удалению изображения товара";
        public string AccessLevelToRedirections => "Уровень доступа к списку перенаправлений";
        public string AccessLevelToAddRedirection => "Уровень доступа к добавлению перенаправления";
        public string AccessLevelToEditRedirection => "Уровень доступа к изменению перенаправления";
        public string AccessLevelToDeleteRedirection => "Уровень доступа к удалению перенаправления";
        public string AccessLevelToTemplates => "Уровень доступа к списку шаблонов";
        public string AccessLevelToAddTemplate => "Уровень доступа к добавлению шаблона";
        public string AccessLevelToEditTemplate => "Уровень доступа к изменению шаблона";
        public string AccessLevelToDeleteTemplate => "Уровень доступа к удалению шаблона";
        public string AccessLevelToChunks => "Уровень доступа к списку частей шаблона";
        public string AccessLevelToAddChunk => "Уровень доступа к добавлению части шаблона";
        public string AccessLevelToEditChunk => "Уровень доступа к изменению части шаблона";
        public string AccessLevelToDeleteChunk => "Уровень доступа к удалению части шаблона";
        public string AccessLevelToFileManager => "Уровень доступа к файловому менеджеру";
        public string AccessLevelToUploadFile => "Уровень доступа к загрузке файла";
        public string AccessLevelToCreateFolder => "Уровень доступа к созданию директории";
        public string AccessLevelToCreateStyle => "Уровень доступа к созданию стиля css";
        public string AccessLevelToCreateScript => "Уровень доступа к созданию скрипта js";
        public string AccessLevelToEditStyle => "Уровень доступа к изменению стиля css";
        public string AccessLevelToEditScript => "Уровень доступа к изменению скрипта js";
        public string AccessLevelToDeleteFileOrFolder => "Уровень доступа к удалению директории или файла";
        public string AccessLevelToUsers => "Уровень доступа к списку пользователей";
        public string AccessLevelToAddUser => "Уровень доступа к добавлению пользователя";
        public string AccessLevelToEditUser => "Уровень доступа к изменению пользователя";
        public string AccessLevelToDeleteUser => "Уровень доступа к удалению пользователя";
        public string AccessLevelToUserActions => "Уровень доступа к списку действий пользователей";
        public string AccessLevelToUserTypes => "Уровень доступа к списку типов пользователей";
        public string AccessLevelToAddUserType => "Уровень доступа к добавлению типа пользователей";
        public string AccessLevelToEditUserType => "Уровень доступа к изменению типа пользователей";
        public string AccessLevelToDeleteUserType => "Уровень доступа к удалению типа пользователей";
        public string AccessLevelToSynonymsForStrings => "Уровень доступа к списку синонимов для строк";
        public string AccessLevelToAddSynonymForString => "Уровень доступа к добавлению синонима для строки";
        public string AccessLevelToEditSynonymForString => "Уровень доступа к изменению синонима для строки";
        public string AccessLevelToDeleteSynonymForString => "Уровень доступа к удалению синонима для строки";
        public string AccessLevelToUserProfile => "Уровень доступа к профилю пользователя";
        public string AccessLevelToEditUserData => "Уровень доступа к изменению данных пользователя";
        public string AccessLevelToGetUserLog => "Уровень доступа к логам пользователя";
        public string AccessLevelToSettings => "Уровень доступа к настройкам";
        public string AccessLevelToEditSettings => "Уровень доступа к изменению настроек";

        public string VeryLowAccessLevel => "Очень низкий уровень доступа";
        public string LowAccessLevel => "Низкий уровень доступа";
        public string MiddleAccessLevel => "Средний уровень доступа";
        public string HighAccessLevel => "Высокий уровень доступа";
        public string VeryHighAccessLevel => "Очень высокий уровень доступа";

        public string CategoryPageSettings => "Настройки страниц с товарами";
        public string NumberOfProductsOnPage => "Количество товаров на странице";
        public string PaginationStyleName => "Название стиля блока с нумерацией";

        public string ProductTemplate => "HTML шаблон товара в списке";

        public string PageNotFoundSettings => "Настройки страницы 404";

        public string SearchPageSettings => "Настройки страницы «Поиск товара»";
        public string MaxNumberOfSymbolsInSearchQuery => "Макс. количество символов в поисковом запросе";

        public string SearchPageTemplate => "Шаблон страницы «Поиск товара»";
        public string PageNotFoundTemplate => "Шаблон страницы 404";
        public string WithoutTemplate => "Без шаблона";

        public string ForcedGarbageCollection => "Принудительная сборка мусора";
        public string ValueToRun => "Значение для запуска";
        public string InputZeroToDisable => "0 - для отключения";
        public string ValueInMegabytes => "Значение в мегабайтах";

        public string SaveButton => "Сохранить";

        public string SettingsSaved => "Настройки сохранены";

        public string DatabaseBackupTitle => "Резервное копирование базы данных";
        public string DatabaseBackupDownload => "Скачать резервную копию";
        public string DatabaseBackupDescription => "Копия содержит данные базы. Изображения, настройки и другие файлы сайта сохраняются отдельно.";
        public string DatabaseBackupPreparing => "Формируем резервную копию…";
        public string DatabaseBackupReady => "Файл сформирован. Скачивание началось.";
        public string DatabaseBackupBusy => "Резервная копия уже формируется или скачивается.";
        public string DatabaseBackupTooLarge => "Размер резервной копии превышает 128 МиБ.";
        public string DatabaseBackupTimeout => "Формирование резервной копии превысило допустимое время.";
        public string DatabaseBackupFailed => "Не удалось сформировать резервную копию.";
    }
}
