using UnityEngine;

namespace SVN.Core
{
    public class SVNNotificationAudio : MonoBehaviour
    {
        public static SVNNotificationAudio Instance { get; private set; }

        [SerializeField] private AudioSource audioSource;

        [Range(0f, 1f)][SerializeField] private float volume = 1.0f;

        private bool _isDestroyed;

        private void Awake()
        {
            _isDestroyed = false;

            if (Instance != null && Instance != this)
            {
                Destroy(this);
                return;
            }

            Instance = this;

            if (audioSource == null)
                audioSource = GetComponent<AudioSource>();

            if (audioSource != null)
                audioSource.playOnAwake = false;
        }

        private void OnDestroy()
        {
            _isDestroyed = true;

            if (Instance == this)
                Instance = null;
        }

        public void PlayCommitSound()
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown)
                return;

            if (audioSource == null)
                audioSource = GetComponent<AudioSource>();

            if (audioSource == null || !audioSource.enabled || audioSource.clip == null)
                return;

            audioSource.volume = Mathf.Clamp01(volume);

            try
            {
                audioSource.Play();
            }
            catch
            {
                // Ignoruj błędy odtwarzania podczas zamykania lub wyłączania obiektu.
            }
        }
    }
}
