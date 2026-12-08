namespace Triada.Data;

/// <summary>Итог применения обновления службой-супервизором.</summary>
public enum UpdateApplyOutcome
{
    /// <summary>Сборка (или резервная копия) применена полностью.</summary>
    Ok,

    /// <summary>Применить не удалось; для установки прежняя сборка возвращена из копии.</summary>
    Failed,

    /// <summary>Прежнюю сборку вернуть не удалось: со смешанной сборкой сервер запускать нельзя.</summary>
    Blocked
}

/// <summary>
/// Замена файлов сборки на остановленном сервере. Общий код веб-сервера (проверки и задание)
/// и службы-супервизора (само копирование). Если копирование новой сборки срывается
/// на середине, здесь же сразу возвращается прежняя сборка из резервной копии.
/// </summary>
public static class UpdateApply
{
    /// <summary>Метка «копирование прервалось, копия ещё не возвращена».</summary>
    public const string FailedMarker = "apply-failed.txt";

    /// <summary>Файл менеджера обновляется отдельно: он может быть занят запущенной службой.</summary>
    public const string ManagerExeName = "Triada.Manager.exe";

    /// <summary>Новая копия менеджера, которую применит следующий запуск службы.</summary>
    public const string PendingManagerName = ManagerExeName + ".pending";

    /// <summary>Временный файл, из которого .pending появляется целиком (атомарная замена).</summary>
    public const string PendingManagerTempName = PendingManagerName + ".tmp";

    /// <summary>Журналы и служебные файлы запуска: не входят в копию сборки и не восстанавливаются.</summary>
    private static readonly string[] RuntimeFileNames =
    {
        "manager.log", "manager.log.1", "server.log", "server.log.1", "stop.flag"
    };

    /// <summary>Обязательные файлы сборки (пути с «/», Windows принимает оба разделителя).</summary>
    public static readonly string[] Required =
    {
        "Triada.dll", "Triada.exe", "coreclr.dll", "wwwroot/index.html"
    };

    /// <summary>
    /// Файлы конкретной установки: порт, внешний адрес, логин владельца, пароли и
    /// настройки менеджера. В пакет они попадают только как шаблоны, поэтому из
    /// пакета их не распаковывают и не копируют поверх работающей установки.
    /// </summary>
    public static readonly string[] LocalFiles =
    {
        "config.cmd", "server.cmd", "owner-password.txt", "manager.settings.json"
    };

    public static bool IsLocalFile(string path)
        => LocalFiles.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Копирует новую сборку в папку сервера. При сбое копирования немедленно возвращает
    /// прежнюю сборку из резервной копии и повторно не запускает копирование; если вернуть
    /// копию не удалось, оставляет метку и возвращает <see cref="UpdateApplyOutcome.Blocked"/>.
    /// </summary>
    public static UpdateApplyOutcome Install(string pkgDir, string appDir, string dataDir,
        string stampDir, string stamp, out string error, out bool restored, Action<string>? log = null)
    {
        error = "";
        restored = false;
        var backupApp = Path.Combine(stampDir, "backup", "app");
        var marker = Path.Combine(stampDir, FailedMarker);

        // Прошлая попытка прервалась, и копию вернуть не удалось: повторяем только возврат,
        // новую сборку больше не копируем.
        if (File.Exists(marker))
        {
            var reason = ReadMarker(marker);
            if (TryRestoreBuild(backupApp, appDir, stamp, out var retryError))
            {
                TryDelete(marker);
                restored = true;
                error = "Копирование новой сборки было прервано" +
                        (reason.Length > 0 ? " (" + reason + ")" : "") +
                        ". Прежняя сборка возвращена из резервной копии.";
                return UpdateApplyOutcome.Failed;
            }
            error = "Не удалось вернуть прежнюю сборку из резервной копии: " + retryError;
            return UpdateApplyOutcome.Blocked;
        }

        foreach (var required in Required)
        {
            if (File.Exists(Path.Combine(pkgDir, required))) continue;
            error = "в пакете нет " + required;
            return UpdateApplyOutcome.Failed;
        }

        try
        {
            // файлы конкретной установки (config.cmd с внешним адресом и т. п.) не трогаем
            CopyTree(pkgDir, appDir, stamp, log, preserveLocal: true);
            return UpdateApplyOutcome.Ok;
        }
        catch (Exception ex)
        {
            TryWrite(marker, ex.Message);
            if (TryRestoreBuild(backupApp, appDir, stamp, out var restoreError))
            {
                TryDelete(marker);
                restored = true;
                error = "Не удалось скопировать новую сборку: " + ex.Message +
                        ". Прежняя сборка возвращена из резервной копии, база не менялась.";
                return UpdateApplyOutcome.Failed;
            }
            error = "Не удалось скопировать новую сборку: " + ex.Message +
                    ". Вернуть прежнюю сборку не удалось: " + restoreError +
                    ". Сервер не запускается со смешанной сборкой, служба повторит возврат копии.";
            return UpdateApplyOutcome.Blocked;
        }
    }

    /// <summary>Возвращает сборку и базу из резервной копии (кнопка «Откатить»).</summary>
    public static UpdateApplyOutcome Rollback(string backupApp, string backupDb, string appDir,
        string dataDir, string stamp, out string error)
    {
        error = "";
        if (!File.Exists(Path.Combine(backupApp, "Triada.dll")))
        {
            error = "нет резервной копии сборки";
            return UpdateApplyOutcome.Failed;
        }
        if (!File.Exists(backupDb))
        {
            error = "нет резервной копии базы";
            return UpdateApplyOutcome.Failed;
        }

        try
        {
            CopyTree(backupApp, appDir, stamp);
        }
        catch (Exception ex)
        {
            error = "не удалось вернуть сборку из резервной копии: " + ex.Message;
            return UpdateApplyOutcome.Blocked;
        }

        try
        {
            RestoreDatabase(backupDb, dataDir);
        }
        catch (Exception ex)
        {
            error = "сборка возвращена, но базу вернуть не удалось: " + ex.Message;
            return UpdateApplyOutcome.Failed;
        }
        return UpdateApplyOutcome.Ok;
    }

    /// <summary>Возвращает прежнюю сборку из копии, повторяя попытки, если файлы ещё заняты.</summary>
    public static bool TryRestoreBuild(string backupApp, string appDir, string stamp, out string error)
    {
        error = "";
        if (!File.Exists(Path.Combine(backupApp, "Triada.dll")))
        {
            error = "нет резервной копии сборки";
            return false;
        }

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                CopyTree(backupApp, appDir, stamp);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                if (attempt < 3) Thread.Sleep(1000);
            }
        }
        return false;
    }

    /// <summary>
    /// Применяет отложенную замену Triada.Manager.exe (Triada.Manager.exe.pending).
    /// Вызывается только после остановки процесса: подменять exe работающей службы нельзя —
    /// переименованный single-file образ перестаёт находить свои сборки и падает.
    /// Следующий запуск читает уже новый файл. Если не вышло, .pending остаётся для повтора.
    /// </summary>
    public static bool ApplyPendingManager(string appDir)
    {
        var dest = Path.Combine(appDir, ManagerExeName);
        var pending = Path.Combine(appDir, PendingManagerName);
        // недокопированный с прошлого запуска файл применять нельзя — убираем
        TryDelete(Path.Combine(appDir, PendingManagerTempName));
        if (!File.Exists(pending)) return false;

        // имя уникально даже для двух вызовов в одну секунду: иначе File.Move(dest, old)
        // упрётся в существующий файл и замена молча не произойдёт
        var old = dest + ".old-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + "-" + Environment.ProcessId;
        try
        {
            // служба выполняется из этого файла, но переименовать запущенный exe можно
            if (File.Exists(dest)) File.Move(dest, old);
            File.Move(pending, dest, true);
        }
        catch
        {
            try { if (!File.Exists(dest) && File.Exists(old)) File.Move(old, dest); } catch { }
            return false;
        }

        TryDelete(old);
        return true;
    }

    // ---------- файловые операции ----------

    private static void CopyTree(string source, string target, string stamp, Action<string>? log = null,
        bool preserveLocal = false)
    {
        if (!Directory.Exists(source)) throw new DirectoryNotFoundException("нет папки " + source);

        var root = Path.GetFullPath(target) + Path.DirectorySeparatorChar;
        string? updater = null;
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            var first = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
            if (string.Equals(first, "data", StringComparison.OrdinalIgnoreCase)) continue;
            if (preserveLocal && IsLocalFile(relative)) continue;
            // журналы запуска не восстанавливаем: иначе откат затирает следы попытки
            if (IsRuntimeFile(relative)) continue;

            // менеджер копируется последним и не может сорвать замену сборки
            if (string.Equals(relative, ManagerExeName, StringComparison.OrdinalIgnoreCase))
            {
                updater = file;
                continue;
            }

            var dest = Path.GetFullPath(Path.Combine(target, relative));
            if (!dest.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("файл вне папки сервера: " + relative);

            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            CopyFile(file, dest, stamp);
        }

        if (updater is not null) CopyUpdater(updater, target, log);
    }

    /// <summary>
    /// Запущенные сборки нельзя перезаписать напрямую: сначала переименовываем занятый файл,
    /// затем копируем новый. Имя старой копии уникально для каждой попытки: прежнее
    /// имя .old-&lt;stamp&gt; могло быть занято работающим образом менеджера, и повторная
    /// замена падала именно на нём.
    /// </summary>
    private static void CopyFile(string source, string dest, string stamp, int attempts = 6)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Copy(source, dest, true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (!File.Exists(dest) || attempt >= attempts)
                    throw new IOException($"не удалось заменить {Path.GetFileName(dest)}: {ex.Message}", ex);
                var old = dest + ".old-" + stamp + "-" + attempt;
                try
                {
                    if (File.Exists(old)) File.Delete(old);
                    File.Move(dest, old, true);
                }
                catch { }
                Thread.Sleep(Math.Min(2000, 250 * attempt));
            }
        }
    }

    /// <summary>
    /// Кладёт Triada.Manager.exe рядом как .pending: работающую службу нельзя подменять
    /// под собой. Применяет файл следующий запуск службы (<see cref="ApplyPendingManager"/>).
    /// </summary>
    private static void CopyUpdater(string source, string target, Action<string>? log)
    {
        // Работающую службу нельзя подменять под собой: после переименования однопучкового
        // (single-file) exe он перестаёт загружать ещё не открытые сборки, и проверка
        // здоровья новой сборки падает. Поэтому новый exe всегда ложится рядом как .pending,
        // а на место его ставит следующий запуск службы (ApplyPendingManager).
        // Копируем во временный файл и переименовываем: оборванная копия не должна
        // остаться под именем .pending, иначе следующий старт поставит её вместо рабочего exe.
        var pending = Path.Combine(target, PendingManagerName);
        var temp = Path.Combine(target, PendingManagerTempName);
        try
        {
            File.Copy(source, temp, true);
            File.Move(temp, pending, true);
            foreach (var old in Directory.EnumerateFiles(target, ManagerExeName + ".old-*"))
                TryDelete(old);
        }
        catch (Exception ex)
        {
            TryDelete(temp);
            // установку сервера это не срывает, но сбой не должен проходить молча
            try
            {
                log?.Invoke("новую копию менеджера не удалось сохранить в " + PendingManagerName +
                            ": " + ex.Message + ". Менеджер останется прежним.");
            }
            catch { }
        }
    }

    private static bool IsRuntimeFile(string relative)
    {
        var name = Path.GetFileName(relative);
        if (name.Contains(".old-", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(name, PendingManagerName, StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(name, PendingManagerTempName, StringComparison.OrdinalIgnoreCase)) return true;
        return RuntimeFileNames.Contains(name, StringComparer.OrdinalIgnoreCase);
    }

    private static void RestoreDatabase(string backupDb, string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        var dbPath = Path.Combine(dataDir, "triada.db");
        var temp = dbPath + ".restore-tmp";
        File.Copy(backupDb, temp, true);
        TryDelete(dbPath + "-wal");
        TryDelete(dbPath + "-shm");
        File.Move(temp, dbPath, true);
    }

    private static string ReadMarker(string marker)
    {
        try
        {
            return File.Exists(marker) ? File.ReadAllText(marker).Trim() : "";
        }
        catch { return ""; }
    }

    private static void TryWrite(string path, string text)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }
        catch { }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
