Init()
{
    thread Setup();
}

Setup()
{
    level endon( "end_game" );
    waittillframeend;

    level waittill( level.notifyTypes.sharedFunctionsInitialized );
    level.eventBus.gamename = "T5";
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
    Print( "[" + logLevel + "] " + message + "\n" );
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
    carrier = maps\_utility::Spawn( "script_origin", self.origin );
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
    return GetPlayers( "all" );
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
    level.integrationZombies.givePerk    = GetFunction( "maps/_zombiemode_perks", "give_perk" );
    level.integrationZombies.dropPowerup = GetFunction( "maps/_zombiemode_powerups", "specific_powerup_drop" );
    level.integrationZombies.setHealth   = GetFunction( "maps/_zombiemode", "ai_calculate_health" );
    level.integrationZombies.doorsNeedUse = false;
    level.integrationZombies.getEnemies  = ::GetEnemies;
    level.integrationZombies.setIgnored  = ::SetIgnored;
    level.integrationZombies.setFlag     = GetFunction( "common_scripts/utility", "flag_set" );
}

SetIgnored( isIgnored )
{
    self.ignoreme = isIgnored;
}

GetEnemies()
{
    return GetAiSpeciesArray( "axis", "all" );
}
