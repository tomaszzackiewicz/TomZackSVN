using System.Collections;
using UnityEngine;
using SVN.Core;

public class SVNTaskbarProgressController : MonoBehaviour
{
    private Coroutine _errorResetRoutine;

    private void OnEnable()
    {
        SVNLogBridge.LogToFile("[Taskbar] Controller enabled.", "TASKBAR");
        SvnRunner.OnProcessingStateChanged += HandleProcessingState;
        SvnRunner.OnOperationError += HandleOperationError;
    }

    private void OnDisable()
    {
        SVNLogBridge.LogToFile("[Taskbar] Controller disabled.", "TASKBAR");
        SvnRunner.OnProcessingStateChanged -= HandleProcessingState;
        SvnRunner.OnOperationError -= HandleOperationError;

        if (_errorResetRoutine != null)
        {
            StopCoroutine(_errorResetRoutine);
            _errorResetRoutine = null;
        }

        WindowsTaskbarProgress.Release();
    }

    private void HandleProcessingState(bool isProcessing)
    {
        UnityMainThreadDispatcher.Enqueue(() =>
        {
            if (this == null) return;

            if (isProcessing)
                WindowsTaskbarProgress.SetState(WindowsTaskbarProgress.TaskbarState.Indeterminate);
            else
                WindowsTaskbarProgress.SetState(WindowsTaskbarProgress.TaskbarState.NoProgress);
        });
    }

    private void HandleOperationError(string errorMessage)
    {
        UnityMainThreadDispatcher.Enqueue(() =>
        {
            if (this == null) return;

            WindowsTaskbarProgress.SetState(WindowsTaskbarProgress.TaskbarState.Error);

            if (_errorResetRoutine != null)
                StopCoroutine(_errorResetRoutine);

            _errorResetRoutine = StartCoroutine(ResetErrorAfterDelay(2f));
        });
    }

    private IEnumerator ResetErrorAfterDelay(float delay)
    {
        yield return new WaitForSeconds(delay);

        if (this == null) yield break;

        WindowsTaskbarProgress.SetState(WindowsTaskbarProgress.TaskbarState.NoProgress);
        _errorResetRoutine = null;
    }
}
