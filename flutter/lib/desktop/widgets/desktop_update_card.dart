import 'dart:convert';
import 'package:flutter/material.dart';
import 'package:flutter_hbb/models/platform_model.dart';

class DesktopUpdateCard extends StatefulWidget {
  const DesktopUpdateCard({super.key});

  @override
  State<DesktopUpdateCard> createState() => _DesktopUpdateCardState();
}

class _DesktopUpdateCardState extends State<DesktopUpdateCard> {
  bool _busy = false;
  bool _scheduled = false;
  String _message = 'Check for Desktop updates.';
  String _status = 'idle';

  @override
  void initState() {
    super.initState();
    _run('state');
  }

  Future<void> _run(String action) async {
    setState(() => _busy = true);
    try {
      final raw = await bind.mainGetCommon(key: 'desktop-update-$action');
      final response = jsonDecode(raw) as Map<String, dynamic>;
      if (!mounted) return;
      setState(() {
        _status = response['status'] as String? ?? 'failed';
        _message =
            response['message'] as String? ?? 'Unable to read update status.';
        _scheduled = response['scheduled_checks'] == true;
      });
    } catch (_) {
      if (mounted) {
        setState(() {
          _status = 'failed';
          _message =
              'Unable to check for updates. Your current installation is retained.';
        });
      }
    } finally {
      if (mounted) setState(() => _busy = false);
    }
  }

  Future<void> _install() async {
    final approved = await showDialog<bool>(
      context: context,
      builder: (context) => AlertDialog(
        title: const Text('Update Desktop?'),
        content: const Text(
            'Close remote sessions before continuing. Desktop will verify the download and ask Windows to install the update.'),
        actions: [
          TextButton(
              onPressed: () => Navigator.pop(context, false),
              child: const Text('Cancel')),
          FilledButton(
              onPressed: () => Navigator.pop(context, true),
              child: const Text('Continue')),
        ],
      ),
    );
    if (approved == true && mounted) await _run('install');
  }

  @override
  Widget build(BuildContext context) {
    return Card(
      margin: const EdgeInsets.only(bottom: 16),
      child: Padding(
        padding: const EdgeInsets.all(16),
        child: Column(crossAxisAlignment: CrossAxisAlignment.start, children: [
          Text('Desktop updates',
              style: Theme.of(context).textTheme.titleMedium),
          const SizedBox(height: 8),
          const Text('Updates from Bungalow Portal.'),
          const SizedBox(height: 8),
          Text(_message),
          if (_busy) const LinearProgressIndicator(),
          const SizedBox(height: 8),
          Wrap(spacing: 8, children: [
            OutlinedButton(
                onPressed: _busy ? null : () => _run('check'),
                child: const Text('Check for updates')),
            if (_status == 'available')
              FilledButton(
                  onPressed: _busy ? null : _install,
                  child: const Text('Install update')),
          ]),
          CheckboxListTile(
            contentPadding: EdgeInsets.zero,
            title: const Text('Check daily while Desktop is running'),
            subtitle: const Text(
                'Updates are installed only when you choose Install update.'),
            value: _scheduled,
            onChanged: _busy
                ? null
                : (value) async {
                    final enabled = value == true;
                    await bind.mainSetLocalOption(
                        key: 'desktop-update-scheduled-checks',
                        value: enabled ? 'Y' : 'N');
                    if (mounted) setState(() => _scheduled = enabled);
                  },
          ),
        ]),
      ),
    );
  }
}
