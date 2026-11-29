namespace WechatMentions
{
    internal static class PetDisplayPolicy
    {
        internal static bool ShouldShow(PetSettings settings, bool ownProcess, string foregroundName, bool interacting)
        {
            if (!settings.Enabled || settings.Visibility == PetVisibility.Hidden) return false;
            return interacting || DisplayPolicy.ShouldShow(settings.Visibility == PetVisibility.Always, ownProcess, foregroundName);
        }
    }
}
