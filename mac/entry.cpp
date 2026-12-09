/* The CLAP entry of the macOS plugins. The Rust plugin, built as a static library with its
   "wrapped" feature, exports its entry as calmsynth_clap_entry; this one hands every call on to
   it, and adds clap-wrapper's Audio Unit factory, which names an Audio Unit for each of the two
   plugins (the instrument and the effect). clap-wrapper builds this file (C++, as clapwrapper/auv2.h is) into the CLAP, and
   links it into the VST3 and the Audio Unit. */
#include <cstring>
#include <clap/clap.h>
#include <clapwrapper/auv2.h>

extern "C" const clap_plugin_entry_t calmsynth_clap_entry;

static bool auv2_info(const clap_plugin_factory_as_auv2_t *factory, uint32_t index, clap_plugin_info_as_auv2_t *info)
{
    (void)factory;
    switch (index)
    {
    case 0: /* com.calmcomputers.calmsynth, the instrument */
        memcpy(info->au_type, "aumu", 5);
        memcpy(info->au_subt, "CmSy", 5);
        return true;
    case 1: /* the effect */
        memcpy(info->au_type, "aufx", 5);
        memcpy(info->au_subt, "CmFx", 5);
        return true;
    default:
        return false;
    }
}

static const clap_plugin_factory_as_auv2_t auv2_factory = {"Calm", "CalmComputers", auv2_info};

static bool entry_init(const char *path) { return calmsynth_clap_entry.init(path); }
static void entry_deinit(void) { calmsynth_clap_entry.deinit(); }
static const void *entry_factory(const char *id)
{
    if (strcmp(id, CLAP_PLUGIN_FACTORY_INFO_AUV2) == 0)
        return &auv2_factory;
    return calmsynth_clap_entry.get_factory(id);
}

extern "C" CLAP_EXPORT const clap_plugin_entry_t clap_entry = {CLAP_VERSION_INIT, entry_init, entry_deinit, entry_factory};
