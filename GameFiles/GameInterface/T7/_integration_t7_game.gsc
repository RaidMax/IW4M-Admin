// What only Black Ops III has. make_t7.py puts it together with the shared scripts

Init()
{
    thread Setup();
}

Setup()
{
    level endon( "game_ended" );
    level endon( "end_game" );
    waittillframeend;

    level waittill( level.notifyTypes.sharedFunctionsInitialized );
    level.eventBus.gamename = "T7";

    if ( SessionModeIsZombiesGame() )
    {
        level.eventTypes.gameEnd = "end_game";
    }

    level.overrideMethods[level.commonFunctions.getTotalShotsFired] = ::GetTotalShotsFired;
    level.overrideMethods[level.commonFunctions.carryPlayer]        = ::CarryPlayer;
    level.overrideMethods[level.commonFunctions.isBot]              = ::IsBotWrapper;
    level.overrideMethods[level.commonFunctions.getXuid]            = ::GetXuidWrapper;
    level.overrideMethods[level.commonFunctions.getTeamBased]       = ::GetTeamBased;
    level.overrideMethods[level.commonFunctions.changeTeam]         = ::ChangeTeam;
    level.overrideMethods[level.commonFunctions.getWeapons]         = ::GetWeapons;
    level.overrideMethods[level.commonFunctions.hurt]               = ::Hurt;
    level.overrideMethods[level.commonFunctions.setInvulnerable]    = ::SetInvulnerable;
    level.overrideMethods[level.commonFunctions.setThirdPerson]     = ::SetThirdPerson;

    scripts\_integration_base::AddClientCommand( "GiveWeapon", true, ::GiveWeaponImpl );

    // the scripts for one of the modes bring what only that has
    if ( IsDefined( level.integrationGiveKillstreak ) )
    {
        scripts\_integration_base::AddClientCommand( "GiveKillstreak", true, ::GiveKillstreakImpl );
        scripts\_integration_base::AddClientCommand( "GivePerk",       true, ::GivePerkImpl );
    }

    level notify( level.notifyTypes.gameFunctionsInitialized );
}

GetTotalShotsFired()
{
    return self.pers["total_shots"];
}

// Ties the player to something that can move. Their view has to stay free, which LinkTo takes from them
CarryPlayer()
{
    carrier = Spawn( "script_origin", self.origin );
    self PlayerLinkTo( carrier );
    return carrier;
}

IsBotWrapper( client )
{
    return client IsTestClient();
}

GetXuidWrapper()
{
    return self GetXuid();
}

GetTeamBased()
{
    return !SessionModeIsZombiesGame() && IsDefined( level.teamBased ) && level.teamBased;
}

ChangeTeam( team )
{
    if ( team == "spectator" )
    {
        self [[level.spectator]]();
        return;
    }

    self [[level.teammenu]]( team );
}

GetWeapons()
{
    return self GetWeaponsList();
}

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

SetThirdPerson( isThirdPerson )
{
    self SetClientThirdPerson( isThirdPerson );
}

GiveWeaponImpl( event, data )
{
    weapon = GetWeapon( data["weaponName"] );

    if ( !IsAlive( self ) || weapon == level.weaponNone )
    {
        scripts\_integration_base::Reply( event, "That is not possible" );
        return;
    }

    self GiveWeapon( weapon );
    self SwitchToWeapon( weapon );
    scripts\_integration_base::Reply( event, self.name + "^7 has been given ^5" + data["weaponName"] );
}

GivePerkImpl( event, data )
{
    self SetPerk( data["perk"] );
    scripts\_integration_base::Reply( event, "Gave ^5" + data["perk"] + "^7 to " + self.name );
}

GiveKillstreakImpl( event, data )
{
    if ( !IsDefined( level.killstreaks[data["killstreak"]] ) )
    {
        scripts\_integration_base::Reply( event, "There is no killstreak called ^5" + data["killstreak"] );
        return;
    }

    self thread [[level.integrationGiveKillstreak]]( data["killstreak"], undefined, true, true );
    scripts\_integration_base::Reply( event, "Gave ^5" + data["killstreak"] + "^7 to " + self.name );
}
