using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace PiWinImage.Windows;

internal static partial class BackupDestinationPicker
{
    private const int Cancelled = unchecked((int)0x800704C7);
    private const uint ForceFileSystem = 0x40;
    private const uint PickFolders = 0x20;
    private const uint PathMustExist = 0x800;
    private const uint OverwritePrompt = 0x2;
    private const uint FileSystemPath = 0x80058000;
    private const uint FileSystemFolder = 0x60000000;
    private static readonly Guid FileSaveDialog = new("C0B4E2F3-BA21-4773-8DBA-335EC946EB8B");
    private static readonly Guid FileOpenDialog = new("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7");
    private static readonly Guid ComputerFolder = new("0AC0837C-BBF8-452A-850D-79D08E667CA7");
    private static readonly Guid WithoutParentState = new("F853DDA5-B378-4C5B-9B9A-BF4E1547E8FC");
    private static readonly Guid WithParentState = new("5484FD8E-C10E-4953-BC94-6068C6F2F1E8");
    private static readonly Guid RestoreWithoutParentState = new("6B69647D-A1D1-45CB-A445-243A020F916E");
    private static readonly Guid RestoreWithParentState = new("C72B36B9-EA93-4B65-990D-67C7B30F24C4");
    private static readonly ComWrappers Wrappers = new StrategyBasedComWrappers();

    public static Task<string?> PickAsync(nint owner, string? parent) => PickAsync(owner, parent, false);

    public static Task<string?> PickExistingAsync(nint owner, string? parent) => PickAsync(owner, parent, true);

    private static Task<string?> PickAsync(nint owner, string? parent, bool existing)
    {
        var completion = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { completion.SetResult(Pick(owner, parent, existing)); }
            catch (Exception ex) { completion.SetException(ex); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    private static string? Pick(nint owner, string? parent, bool existing)
    {
        var classId = existing ? FileOpenDialog : FileSaveDialog;
        var dialogId = typeof(IFileDialog).GUID;
        Marshal.ThrowExceptionForHR(CoCreateInstance(ref classId, nint.Zero, 1, ref dialogId, out var dialogPointer));
        IFileDialog dialog;
        try { dialog = Wrap<IFileDialog>(dialogPointer); }
        finally { Marshal.Release(dialogPointer); }
        try
        {
            var clientId = existing
                ? (parent is null ? RestoreWithoutParentState : RestoreWithParentState)
                : (parent is null ? WithoutParentState : WithParentState);
            dialog.SetClientGuid(ref clientId);
            dialog.GetOptions(out var options);
            dialog.SetOptions(existing
                ? options | ForceFileSystem | PickFolders | PathMustExist
                : (options | ForceFileSystem) & ~OverwritePrompt);
            dialog.SetTitle(existing ? "Choose an existing backup folder to restore"
                : "Choose a backup folder: enter its name in File name");
            dialog.SetOkButtonLabel("Select");

            var itemId = typeof(IShellItem).GUID;
            nint folder;
            if (parent is null)
            {
                var computerFolder = ComputerFolder;
                Marshal.ThrowExceptionForHR(SHGetKnownFolderItem(ref computerFolder, 0, nint.Zero, ref itemId, out folder));
            }
            else
            {
                Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(parent, nint.Zero, ref itemId, out folder));
            }
            try
            {
                if (parent is null) dialog.SetDefaultFolder(folder);
                else dialog.SetFolder(folder);
            }
            finally { Marshal.Release(folder); }

            if (existing) return GetPath(dialog, dialog.Show(owner));

            var events = new DialogEvents();
            var unknown = Wrappers.GetOrCreateComInterfaceForObject(events, CreateComInterfaceFlags.None);
            nint eventPointer;
            try
            {
                var eventsId = typeof(IFileDialogEvents).GUID;
                Marshal.ThrowExceptionForHR(Marshal.QueryInterface(unknown, in eventsId, out eventPointer));
            }
            finally { Marshal.Release(unknown); }
            try
            {
                dialog.Advise(eventPointer, out var cookie);
                try
                {
                    var result = dialog.Show(owner);
                    if (events.Error is not null) throw new InvalidOperationException("Could not read the selected folder.", events.Error);
                    return GetPath(dialog, result);
                }
                finally { dialog.Unadvise(cookie); }
            }
            finally { Marshal.Release(eventPointer); }
        }
        finally { ReleaseWrapper(dialog); }
    }

    private static string? GetPath(IFileDialog dialog, int result)
    {
        if (result == Cancelled) return null;
        Marshal.ThrowExceptionForHR(result);
        dialog.GetResult(out var selectedPointer);
        IShellItem selected;
        try { selected = Wrap<IShellItem>(selectedPointer); }
        finally { Marshal.Release(selectedPointer); }
        try
        {
            selected.GetDisplayName(FileSystemPath, out var path);
            return path;
        }
        finally { ReleaseWrapper(selected); }
    }

    private static T Wrap<T>(nint pointer) where T : class =>
        (T)Wrappers.GetOrCreateObjectForComInstance(pointer, CreateObjectFlags.UniqueInstance);

    private static void ReleaseWrapper<T>(T wrapper) where T : class =>
        ((ComObject)(object)wrapper).FinalRelease();

    [DllImport("ole32.dll", PreserveSig = true)]
    private static extern int CoCreateInstance(ref Guid classId, nint outer, uint context, ref Guid iid, out nint result);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(string path, nint context, ref Guid iid, out nint item);

    [DllImport("shell32.dll", PreserveSig = true)]
    private static extern int SHGetKnownFolderItem(ref Guid folderId, uint flags, nint token, ref Guid iid, out nint item);

    [GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16), Guid("42F85136-DB7E-439C-85F1-E4075D135FC8")]
    internal partial interface IFileDialog
    {
        // Methods must remain in native IFileDialog vtable order.
        [PreserveSig] int Show(nint owner);
        void SetFileTypes(uint count, nint types);
        void SetFileTypeIndex(uint index);
        void GetFileTypeIndex(out uint index);
        void Advise(nint events, out uint cookie);
        void Unadvise(uint cookie);
        void SetOptions(uint options);
        void GetOptions(out uint options);
        void SetDefaultFolder(nint folder);
        void SetFolder(nint folder);
        void GetFolder(out nint folder);
        [PreserveSig] int GetCurrentSelection(out nint item);
        void SetFileName(string name);
        void GetFileName(out string name);
        void SetTitle(string title);
        void SetOkButtonLabel(string text);
        void SetFileNameLabel(string label);
        void GetResult(out nint item);
        void AddPlace(nint item, uint alignment);
        void SetDefaultExtension(string extension);
        void Close(int result);
        void SetClientGuid(ref Guid guid);
    }

    [GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16), Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE")]
    internal partial interface IShellItem
    {
        void BindToHandler(nint context, ref Guid handler, ref Guid iid, out nint result);
        void GetParent(out nint item);
        void GetDisplayName(uint kind, out string name);
        void GetAttributes(uint mask, out uint attributes);
        void Compare(nint other, uint hint, out int order);
    }

    [GeneratedComInterface, Guid("973510DB-7D7F-452B-8975-74A85828D354")]
    internal partial interface IFileDialogEvents
    {
        [PreserveSig] int OnFileOk(nint dialog);
        [PreserveSig] int OnFolderChanging(nint dialog, nint folder);
        [PreserveSig] int OnFolderChange(nint dialog);
        [PreserveSig] int OnSelectionChange(nint dialog);
        [PreserveSig] int OnShareViolation(nint dialog, nint item, out uint response);
        [PreserveSig] int OnTypeChange(nint dialog);
        [PreserveSig] int OnOverwrite(nint dialog, nint item, out uint response);
    }

    [GeneratedComClass]
    internal sealed partial class DialogEvents : IFileDialogEvents
    {
        public Exception? Error { get; private set; }
        private string? copiedPath;
        private string? copiedName;

        public int OnFileOk(nint dialog) => 0;
        public int OnFolderChanging(nint dialog, nint folder) => 0;

        public int OnFolderChange(nint dialogPointer)
        {
            if (copiedPath is null) return 0;
            try
            {
                var dialog = Wrap<IFileDialog>(dialogPointer);
                try
                {
                    dialog.GetFolder(out var folderPointer);
                    IShellItem folder;
                    try { folder = Wrap<IShellItem>(folderPointer); }
                    finally { Marshal.Release(folderPointer); }
                    try
                    {
                        folder.GetAttributes(FileSystemFolder, out var attributes);
                        if ((attributes & FileSystemFolder) == FileSystemFolder)
                        {
                            folder.GetDisplayName(FileSystemPath, out var path);
                            dialog.GetFileName(out var name);
                            if (string.Equals(path, copiedPath, StringComparison.OrdinalIgnoreCase) && name == copiedName)
                                dialog.SetFileName(string.Empty);
                        }
                    }
                    finally { ReleaseWrapper(folder); }
                }
                finally { ReleaseWrapper(dialog); }
                copiedPath = null;
                copiedName = null;
                return 0;
            }
            catch (Exception ex)
            {
                Error = ex;
                return Marshal.GetHRForException(ex);
            }
        }

        public int OnSelectionChange(nint dialogPointer)
        {
            try
            {
                var dialog = Wrap<IFileDialog>(dialogPointer);
                try
                {
                    if (dialog.GetCurrentSelection(out var itemPointer) < 0 || itemPointer == nint.Zero) return 0;
                    IShellItem item;
                    try { item = Wrap<IShellItem>(itemPointer); }
                    finally { Marshal.Release(itemPointer); }
                    try
                    {
                        item.GetAttributes(FileSystemFolder, out var attributes);
                        if ((attributes & FileSystemFolder) != FileSystemFolder) return 0;
                        item.GetDisplayName(FileSystemPath, out var path);
                        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
                        if (name.Length > 0)
                        {
                            copiedPath = path;
                            copiedName = name;
                            dialog.SetFileName(name);
                        }
                    }
                    finally { ReleaseWrapper(item); }
                }
                finally { ReleaseWrapper(dialog); }
                return 0;
            }
            catch (Exception ex)
            {
                Error = ex;
                return Marshal.GetHRForException(ex);
            }
        }

        public int OnShareViolation(nint dialog, nint item, out uint response) { response = 0; return 0; }
        public int OnTypeChange(nint dialog) => 0;
        public int OnOverwrite(nint dialog, nint item, out uint response) { response = 0; return 0; }
    }
}
