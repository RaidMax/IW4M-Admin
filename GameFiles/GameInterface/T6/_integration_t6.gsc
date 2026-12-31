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
    level.eventBus.gamename = "T6";

    if ( SessionModeIsZombiesGame() )
    {
        level.eventTypes.gameEnd = "end_game";
    }
    else
    {
        scripts\_integration_base::AddClientCommand( "GivePerk", true, ::GivePerkImpl );
    }

    scripts\_integration_base::RegisterLogger( ::Log2Console );

    level.overrideMethods[level.commonFunctions.getTotalShotsFired] = ::GetTotalShotsFired;
    level.overrideMethods[level.commonFunctions.carryPlayer]        = ::CarryPlayer;
    level.overrideMethods[level.commonFunctions.hurt]               = ::Hurt;
    level.overrideMethods[level.commonFunctions.isBot]              = ::IsBotWrapper;
    level.overrideMethods[level.commonFunctions.getXuid]            = ::GetXuidWrapper;
    level.overrideMethods[level.commonFunctions.getTeamBased]       = ::GetTeamBased;
    level.overrideMethods[level.commonFunctions.changeTeam]         = ::ChangeTeam;
    level.overrideMethods[level.commonFunctions.getWeapons]         = ::GetWeapons;
    level.overrideMethods[level.commonFunctions.setInvulnerable]    = ::SetInvulnerable;
    level.overrideMethods[level.commonFunctions.setThirdPerson]     = ::SetThirdPerson;
    level.overrideMethods[level.commonFunctions.showAlert]          = ::ShowAlert;

    scripts\_integration_base::AddClientCommand( "GiveWeapon", true,  ::GiveWeaponImpl );

    level notify( level.notifyTypes.gameFunctionsInitialized );
}

Log2Console( logLevel, message )
{
    Print( "[" + logLevel + "] " + message + "\n" );
}

GetTotalShotsFired()
{
    return self.pers["total_shots"];
}

IsBotWrapper( client )
{
    return client maps\mp\_utility::is_bot();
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
    return self GetXUID();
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

SetThirdPerson( isThirdPerson )
{
    self SetClientThirdPerson( int( isThirdPerson ) );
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

ShowAlert( title, message )
{
    self thread OldNotifyMessage( title, message, undefined, ( 1, 0, 0 ), "mpl_sab_ui_suitcasebomb_timer", 7.5 );
}

/*
1:1 the same on MP and ZM but in different includes. Since we probably want to be able to send Alerts on non teambased wagermatches use our own copy.
*/
oldnotifymessage( titletext, notifytext, iconname, glowcolor, sound, duration )
{
	/*if ( level.wagermatch && !level.teambased )
	{
		return;
	}*/
	notifydata = spawnstruct();
	notifydata.titletext = titletext;
	notifydata.notifytext = notifytext;
	notifydata.iconname = iconname;
	notifydata.sound = sound;
	notifydata.duration = duration;
	self.startmessagenotifyqueue[ self.startmessagenotifyqueue.size ] = notifydata;
	self notify( "received award" );
}

//////////////////////////////////
// Commands
/////////////////////////////////

GiveWeaponImpl( event, data )
{
    // the zombies would take it for cheating
    if ( IsDefined( level.player_too_many_weapons_monitor ) && level.player_too_many_weapons_monitor )
    {
        level.player_too_many_weapons_monitor = false;
        self notify( "stop_player_too_many_weapons_monitor" );
    }

    self scripts\_integration_commands::GiveWeaponImpl( event, data );
}

GivePerkImpl( event, data )
{
    self SetPerk( data["perk"] );
    scripts\_integration_base::Reply( event, "Gave ^5" + data["perk"] + "^7 to " + self.name );
}
