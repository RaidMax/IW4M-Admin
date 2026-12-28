Init()
{
    thread Setup();
}

Setup()
{
    level endon( "end_game" );
    waittillframeend;

    level waittill( level.notifyTypes.sharedFunctionsInitialized );
    level.eventBus.gamename = "T4";
    level.eventTypes.gameEnd = "end_game";

    scripts\_integration_base::RegisterLogger( ::Log2Console );
    SetupZombies();

    level.overrideMethods[level.commonFunctions.getTotalShotsFired]     = ::GetTotalShotsFired;
    level.overrideMethods[level.commonFunctions.carryPlayer]            = ::CarryPlayer;
    level.overrideMethods[level.commonFunctions.hurt]                   = ::Hurt;
    level.overrideMethods[level.commonFunctions.isBot]                  = ::IsBotWrapper;
    level.overrideMethods[level.commonFunctions.getXuid]                = ::GetXuidWrapper;
    level.overrideMethods[level.commonFunctions.getTeamBased]           = ::GetTeamBased;
    level.overrideMethods[level.commonFunctions.getAllPlayers]          = ::GetAllPlayers;
    level.overrideMethods[level.commonFunctions.getWeapons]             = ::GetWeapons;
    level.overrideMethods[level.commonFunctions.setInvulnerable]        = ::SetInvulnerable;

    level notify( level.notifyTypes.gameFunctionsInitialized );
}

Log2Console( logLevel, message )
{
    println( "[" + logLevel + "] " + message );
}

// zombies does not count shots
GetTotalShotsFired()
{
    return 0;
}

IsBotWrapper( client )
{
    return IsDefined( client.pers["isBot"] ) && client.pers["isBot"];
}

// Ties the player to something that can move. Their view has to stay free, which LinkTo takes from them
CarryPlayer()
{
    carrier = Spawn( "script_origin", self.origin );
    self PlayerLinkTo( carrier );
    return carrier;
}

GetXuidWrapper()
{
    return self GetGuid();
}

GetTeamBased()
{
    return false;
}

GetAllPlayers()
{
    return GetPlayers();
}

GetWeapons()
{
    return self GetWeaponsList();
}

// Setting the health would change its maximum as well
Hurt( damage )
{
    self DoDamage( damage, self.origin );
}

SetInvulnerable( isInvulnerable )
{
    if ( isInvulnerable )
    {
        self EnableInvulnerability();
    }
    else
    {
        self DisableInvulnerability();
    }
}

//////////////////////////////////
// For _integration_commands_zm
/////////////////////////////////

SetupZombies()
{
    level.integrationZombies = SpawnStruct();
    level.integrationZombies.revive      = GetFunction( "maps/_laststand", "revive_force_revive" );
    level.integrationZombies.respawn     = GetFunction( "maps/_zombiemode", "spectator_respawn" );
    level.integrationZombies.addPoints   = GetFunction( "maps/_zombiemode_score", "add_to_player_score" );
    level.integrationZombies.showPerk    = GetPerkFunction( "perk_hud_create" );
    level.integrationZombies.watchPerk   = GetPerkFunction( "perk_think" );
    level.integrationZombies.powerupDrop = GetFunction( "maps/_zombiemode_powerups", "powerup_drop" );
    level.integrationZombies.doorsNeedUse = true;

    if ( IsDefined( level.integrationZombies.showPerk ) && IsDefined( level.integrationZombies.watchPerk ) )
    {
        level.integrationZombies.givePerk = ::GivePerk;
    }

    if ( IsDefined( level.integrationZombies.powerupDrop ) )
    {
        level.integrationZombies.dropPowerup = ::DropPowerup;
    }

    level.integrationZombies.getEnemies  = ::GetEnemies;
    level.integrationZombies.setIgnored  = ::SetIgnored;
    level.integrationZombies.setFlag     = common_scripts\utility::flag_set;
}

SetIgnored( isIgnored )
{
    self.ignoreme = isIgnored;
}

GetEnemies()
{
    return GetAiSpeciesArray( "axis", "all" );
}

// Without the bottle, but with all that comes after it
GivePerk( perk )
{
    self SetPerk( perk );

    if ( perk == "specialty_armorvest" )
    {
        self.maxhealth = level.zombie_vars["zombie_perk_juggernaut_health"];
        self.health = self.maxhealth;
    }

    self [[level.integrationZombies.showPerk]]( perk );
    self thread [[level.integrationZombies.watchPerk]]( perk );
}

GetPerkFunction( name )
{
    found = GetFunction( "maps/_zombiemode_perks", name );

    if ( !IsDefined( found ) )
    {
        found = GetFunction( "maps/nazi_zombie_sumpf_perks", name );
    }

    return found;
}

// The game drops the next one of a list, so that has to be the one
DropPowerup( powerup, position )
{
    list = level.zombie_powerup_array;
    index = level.zombie_powerup_index;

    level.zombie_powerup_array = [];
    level.zombie_powerup_array[0] = powerup;
    level.zombie_powerup_index = 0;
    level.powerup_drop_count = 0;
    level.zombie_vars["zombie_drop_item"] = 1;

    [[level.integrationZombies.powerupDrop]]( position );

    level.zombie_powerup_array = list;
    level.zombie_powerup_index = index;
}
