// For zombies on Black Ops III, beside _integration_t7
#using scripts\shared\flag_shared;
#using scripts\shared\ai\zombie_utility;
#using scripts\zm\_zm;
#using scripts\zm\_zm_laststand;
#using scripts\zm\_zm_perks;
#using scripts\zm\_zm_powerups;
#using scripts\zm\_zm_score;
#using scripts\zm\_zm_utility;

#namespace integration_zm;

function autoexec start()
{
    level.integrationZombies = SpawnStruct();
    level.integrationZombies.revive       = &zm_laststand::auto_revive;
    level.integrationZombies.respawn      = &zm::spectator_respawn;
    level.integrationZombies.addPoints    = &zm_score::add_to_player_score;
    level.integrationZombies.givePerk     = &zm_perks::give_perk;
    level.integrationZombies.dropPowerup  = &zm_powerups::specific_powerup_drop;
    level.integrationZombies.getEnemies   = &zombie_utility::get_round_enemy_array;
    level.integrationZombies.gotoRound    = &zm_utility::zombie_goto_round;
    level.integrationZombies.setFlag      = &flag::set;
    level.integrationZombies.setIgnored   = &SetIgnored;
    level.integrationZombies.doorsNeedUse = false;
}

// The game counts who wants a player to be ignored, so this must not set it itself
function SetIgnored( isIgnored )
{
    if ( isIgnored )
    {
        self zm_utility::increment_ignoreme();
    }
    else
    {
        self zm_utility::decrement_ignoreme();
    }
}
