// For multiplayer on Black Ops III, beside _integration_t7
#using scripts\mp\killstreaks\_killstreaks;

#namespace integration_mp;

function autoexec start()
{
    level.integrationGiveKillstreak = &killstreaks::give;
}
