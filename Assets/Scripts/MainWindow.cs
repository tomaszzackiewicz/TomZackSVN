using System;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.Events;

namespace SVN.Core
{
    public class MainWindow : MonoBehaviour
    {
        private SVNUI svnUI;
        private SVNManager svnManager;
        private SVNTerminal terminal;
        private TMP_InputField _boundInputField;

        private bool isExpanded;
        private bool _isDestroyed;

        private UnityAction<string> _terminalSubmitHandler;

        private void Awake()
        {
            _terminalSubmitHandler = _ => ExecuteTerminalCommand();
        }

        private void OnEnable()
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown) return;

            RefreshReferences();
            terminal?.SetInputField(svnUI?.TerminalInputField);
            BindTerminalInput(svnUI?.TerminalInputField);
        }

        private void Start()
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown) return;

            RefreshReferences();
            terminal?.SetInputField(svnUI?.TerminalInputField);
            BindTerminalInput(svnUI?.TerminalInputField);
        }

        private void OnDisable()
        {
            UnbindTerminalInput();
        }

        private void OnDestroy()
        {
            _isDestroyed = true;
            UnbindTerminalInput();

            _terminalSubmitHandler = null;
            terminal = null;
            svnManager = null;
            svnUI = null;
        }

        private void RefreshReferences()
        {
            svnUI = SVNUI.Instance;
            svnManager = SVNManager.Instance;
            terminal = svnManager?.GetModule<SVNTerminal>();
        }

        private void BindTerminalInput(TMP_InputField inputField)
        {
            if (ReferenceEquals(_boundInputField, inputField))
                return;

            UnbindTerminalInput();

            _boundInputField = inputField;
            if (_boundInputField == null || _terminalSubmitHandler == null)
                return;

            _boundInputField.onEndEdit.RemoveAllListeners();
            _boundInputField.onSubmit.RemoveListener(_terminalSubmitHandler);
            _boundInputField.onSubmit.AddListener(_terminalSubmitHandler);
        }

        private void UnbindTerminalInput()
        {
            if (_boundInputField != null && _terminalSubmitHandler != null)
            {
                try { _boundInputField.onSubmit.RemoveListener(_terminalSubmitHandler); }
                catch { }
            }

            _boundInputField = null;
        }

        public void ExecuteCommand() => ExecuteTerminalCommand();

        private T Module<T>() where T : SVNBase
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown) return null;

            if (svnManager == null)
                svnManager = SVNManager.Instance;

            T module = svnManager?.GetModule<T>();
            if (module == null)
                LogErrorSafe($"[MainWindow] {typeof(T).Name} module is not available.");

            return module;
        }

        public void Button_ToggleExpand()
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown) return;

            SVNStatus statusModule = Module<SVNStatus>();
            if (statusModule == null) return;

            var data = statusModule.GetCurrentData();
            bool anyExpanded = false;

            if (data != null)
            {
                for (int i = 0; i < data.Count; i++)
                {
                    var entry = data[i];
                    if (entry != null && entry.IsFolder && entry.IsExpanded)
                    {
                        anyExpanded = true;
                        break;
                    }
                }
            }

            if (anyExpanded)
            {
                statusModule.CollapseAll();
                isExpanded = false;
            }
            else
            {
                statusModule.ExpandAll();
                isExpanded = true;
            }
        }

        public void ExecuteTerminalCommand()
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown) return;

            if (terminal == null)
            {
                if (svnManager == null) svnManager = SVNManager.Instance;
                terminal = svnManager?.GetModule<SVNTerminal>();
            }

            terminal?.ExecuteTerminalCommand();
        }

        public void Button_TerminalSubmit() => ExecuteTerminalCommand();

        public void Button_CancelTerminalCommand()
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown) return;
            terminal?.Cancel();
            FocusTerminalInput();
        }

        public void Button_ClearTerminalLog()
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown) return;
            terminal?.ClearLog();
            FocusTerminalInput();
        }

        private void FocusTerminalInput()
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown) return;

            TMP_InputField input = _boundInputField ?? svnUI?.TerminalInputField;
            if (input == null) return;

            input.SetTextWithoutNotify(string.Empty);
            input.Select();
            input.ActivateInputField();
        }

        public void Button_ClearMainLog()
        {
            if (SVNLogBridge.IsShuttingDown) return;
            try { SVNLogBridge.ClearConsole(); } catch { }
        }

        public void Button_ClearAllLogs()
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown) return;

            try { SVNLogBridge.ClearConsole(); } catch { }
            terminal?.ClearLog();

            if (svnUI?.ResolveLogConsole != null)
            {
                try { SVNLogBridge.UpdateUIField(svnUI.ResolveLogConsole, string.Empty, "RESOLVE", false); }
                catch { }
            }

            FocusTerminalInput();
        }

        public void Button_Load() { var m = Module<SVNLoad>(); m?.LoadRepoPathAndRefresh(); }
        public void Button_Update() { var m = Module<SVNUpdate>(); m?.Update(); }
        public void Button_CancelUpdate() { var m = Module<SVNUpdate>(); m?.CancelUpdate(); }
        public void Button_Refresh() { var m = Module<SVNStatus>(); m?.ShowOnlyModified(); }
        public void Button_Log() { var m = Module<SVNLog>(); m?.ShowLog(); }
        public void Button_RevertAllMissing() { var m = Module<SVNCommit>(); m?.ExecuteRevertAllMissing(); }
        public void Button_ShowOnlyIgnored() { var m = Module<SVNIgnore>(); m?.RefreshIgnoredPanel(); }
        public void Button_Explore() { var m = Module<SVNExternal>(); m?.OpenInExplorer(); }
        public void Button_ShowToCommit() { var m = Module<SVNCommit>(); m?.ShowWhatWillBeCommitted(); }
        public void Button_CheckRemoteModifications() { var m = Module<SVNUpdate>(); m?.CheckRemoteModificationsButton(); }
        public void Button_OpenLogs()
        {
            if (SVNLogBridge.IsShuttingDown) return;
            try { SVNLogger.OpenLogFolder(); } catch { }
        }
        public void Button_RevertAll() { var m = Module<SVNRevert>(); m?.RevertAll(); }
        public void Button_RevertSelected() { var m = Module<SVNRevert>(); m?.RevertSelected(); }
        public void Button_CancelRevert() { var m = Module<SVNRevert>(); m?.CancelRevert(); }
        public void Button_Add() { var m = Module<SVNAdd>(); m?.AddAll(); }
        public void Button_AddSelected() { var m = Module<SVNAdd>(); m?.AddSelected(); }
        public void Button_FixMissing() { var m = Module<SVNMissing>(); m?.FixMissingFiles(); }
        public void Button_DiscardUntracked() { var m = Module<SVNClean>(); m?.DiscardUnversioned(); }
        public void Button_GoUpRepoBrowser() { var m = Module<SVNRepoBrowser>(); m?.GoUp(); }
        public void Button_CollapsAll() { var m = Module<SVNRepoBrowser>(); m?.CollapseAllToRoot(); }
        public void Button_TestConnection() { var m = Module<SVNExternal>(); m?.TestConnection(); }
        public void Button_TakeSnapshot() { var m = Module<SVNSnapshot>(); m?.ExecuteCreateSnapshot(); }
        public void Button_RestoreSnapshot() { var m = Module<SVNSnapshot>(); m?.ExecuteRestoreSnapshot(); }
        public void Button_DeleteSnapshot() { var m = Module<SVNSnapshot>(); m?.ExecuteDeleteSnapshot(); }

        private static void LogErrorSafe(string message)
        {
            if (SVNLogBridge.IsShuttingDown) return;
            try { SVNLogBridge.LogError(message); } catch { }
        }
    }
}
