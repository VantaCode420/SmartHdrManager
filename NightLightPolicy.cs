namespace SmartHdrManager
{
    /// <summary>
    /// Decides whether the saved Night Light state may be restored. Kept free of Windows dependencies
    /// so the schedule/ownership rules can be tested directly.
    /// </summary>
    internal static class NightLightPolicy
    {
        /// <summary>
        /// True when restoring would overwrite a newer state: the value is already back to the saved
        /// state, changed by the user/program, or changed by the Night Light schedule after the app's
        /// own write.
        /// </summary>
        internal static bool ShouldSkipRestore(NightLightState current, NightLightState original,
                                               bool expectedCurrentEnabled, ulong appliedModified,
                                               out string message)
        {
            if (current.Enabled == original.Enabled)
            {
                message = string.Empty;
                return true;
            }

            if (current.Enabled != expectedCurrentEnabled)
            {
                message = "Night light was changed by you or its schedule – left as it is.";
                return true;
            }

            // The schedule can write the same on/off state again (for example at sunrise while Night
            // Light is already off). The newer timestamp and the scheduled cause mean the schedule has
            // taken over; restoring the pre-HDR state would contradict it.
            if (current.TransitionCause == NightLightTransitionCause.Scheduled &&
                current.ModifiedUnixSeconds > appliedModified)
            {
                message = "Night light was changed by its schedule while HDR was on – left as it is.";
                return true;
            }

            message = string.Empty;
            return false;
        }

        /// <summary>True when the settings value was changed by the user or Windows after our write.</summary>
        internal static bool ShouldSkipSettingsRestore(NightLightSettings current, ulong appliedModified,
                                                       out string message)
        {
            if (current.ModifiedUnixSeconds > appliedModified)
            {
                message = "Night light settings were changed while HDR was on – left as they are.";
                return true;
            }

            message = string.Empty;
            return false;
        }
    }
}
